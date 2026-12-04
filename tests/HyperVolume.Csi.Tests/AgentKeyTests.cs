extern alias driver;

using driver::HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests;

/// <summary>The key through the client: read per request, rotation, the single invalidKey retry and its rate limit (design §8).</summary>
public sealed class AgentKeyTests : IAsyncLifetime
{
    private AgentHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [LinuxFact]
    public async Task EveryRequest_ReadsTheKeyFile_SoARotationNeedsNoRestart()
    {
        var pool = _h.Model.Pools[PoolName];
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        // auth rotate-key --grace-minutes 60, then the Secret is updated.
        pool.PreviousKey = Key;
        pool.Key = "new-key-0a1b2c3d";
        File.WriteAllText(_h.KeyFile, "new-key-0a1b2c3d\n");
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        // The grace period ends: only the new key works, on the same connection.
        pool.PreviousKey = null;
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        Assert.Equal([Key, "new-key-0a1b2c3d", "new-key-0a1b2c3d"], _h.Received(CapacityRequest.TypeName).Select(r => r.PresentedKey));
        Assert.Single(_h.Server.Connections);
    }

    [LinuxFact]
    public async Task InvalidKey_IsReReadAndRetriedOnce()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        // Right after a rotation the agent can refuse the new key for a few seconds.
        _h.Server.Faults.Add(CapacityRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.InvalidKey));
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        Assert.Equal(["unauthorized:InvalidKey", "capacity"], _h.Received(CapacityRequest.TypeName).Skip(1).Select(r => r.Reply));
        Assert.Contains(_h.Logs.Entries, e => e.Contains("re-reading the key file and retrying once", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task InvalidKeyRetries_AreRateLimitedPerProcess()
    {
        _h.Model.Pools[PoolName].Key = "rotated-key";

        // First request: refused, re-read, retried, refused again.
        Assert.IsType<AgentUnauthorized>((await _h.Client.CapacityAsync()).Value);
        Assert.Equal(2, _h.Received(CapacityRequest.TypeName).Count);

        // Within the interval: refused, no retry (a wrong Secret must not loop against the agent).
        Assert.IsType<AgentUnauthorized>((await _h.Client.GetVolumeAsync("pvc-1", null)).Value);
        Assert.Single(_h.Received(GetVolumeRequest.TypeName));

        // After the interval the retry is allowed again, and the Secret has been fixed meanwhile.
        await _h.Advance(TimeSpan.FromSeconds(5));
        _h.Model.Pools[PoolName].Key = Key;
        _h.Server.Faults.Add(CapacityRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.InvalidKey));
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
    }

    [LinuxFact]
    public async Task MissingKeyReply_IsNotRetried()
    {
        _h.Server.Faults.Add(CapacityRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.MissingKey));

        var unauthorized = Assert.IsType<AgentUnauthorized>((await _h.Client.CapacityAsync()).Value);

        Assert.Equal(UnauthorizedReason.MissingKey, unauthorized.Reason);
        Assert.Single(_h.Received(CapacityRequest.TypeName));
    }

    [LinuxFact]
    public async Task TheKey_NeverReachesTheLog()
    {
        // Every path that logs: wrong key and its retry, a resend, a timeout, unreachable, recovery.
        _h.Model.Pools[PoolName].Key = "rotated-key";
        await _h.Client.CapacityAsync();
        _h.Model.Pools[PoolName].Key = Key;
        _h.Server.Faults.DropNext(CapacityRequest.TypeName);
        await _h.Client.CapacityAsync();
        _h.Server.Faults.NeverReplyNext(CapacityRequest.TypeName);
        var call = _h.Client.CapacityAsync();
        await Eventually(() => _h.Server.HeldReplies == 1, "the request to be held");
        await _h.Advance(TimeSpan.FromSeconds(30));
        await Within(call);
        _h.Transport.Fail = true;
        await _h.Advance(TimeSpan.FromSeconds(1));
        await _h.Client.CapacityAsync();
        _h.Transport.Fail = false;
        await _h.Advance(TimeSpan.FromSeconds(2));
        await _h.Client.CapacityAsync();

        Assert.NotEmpty(_h.Logs.Entries);
        Assert.DoesNotContain(Key[..10], _h.Logs.Everything, StringComparison.Ordinal);
        Assert.DoesNotContain("rotated-key", _h.Logs.Everything, StringComparison.Ordinal);
    }
}
