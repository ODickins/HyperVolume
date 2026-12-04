using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// The single-instance guard. Each test uses its own <c>Global\</c> name, so a dev box running the real service (which
/// holds <see cref="AgentInstanceLock.MutexName"/>) doesn't interfere.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentInstanceLockTests
{
    private static string TestName() => $@"Global\HyperVolume.Agent.Test.{Guid.NewGuid():N}";

    /// <summary>Runs <paramref name="action"/> on a thread of its own and waits for it (the lock must be thread-independent).</summary>
    private static T OnOtherThread<T>(Func<T> action)
    {
        T result = default!;
        var thread = new Thread(() => result = action());
        thread.Start();
        thread.Join();
        return result;
    }

    [WindowsElevatedFact]
    public void Acquire_SecondIsRefused_ReleaseThenAcquireAgain()
    {
        var name = TestName();
        var first = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        Assert.False(first.WasAbandoned);

        Assert.IsType<InstanceLockHeld>(OnOtherThread(() => AgentInstanceLock.TryAcquire(TimeSpan.Zero, name)).Value);
        Assert.IsType<InstanceLockHeld>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value); // the same thread too: the holder is a thread of its own

        first.Lock.Dispose();
        first.Lock.Dispose(); // idempotent

        var again = Assert.IsType<InstanceLockAcquired>(OnOtherThread(() => AgentInstanceLock.TryAcquire(TimeSpan.Zero, name)).Value);
        Assert.False(again.WasAbandoned);
        again.Lock.Dispose();
    }

    [WindowsElevatedFact]
    public async Task UnderTheScm_WaitsForAHolderToRelease_ThenAcquires()
    {
        // A service start right after STOPPED: the old process may still hold the lock for a moment.
        var name = TestName();
        var first = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        var waiting = Task.Run(() => AgentInstanceLock.TryAcquire(AgentInstanceLock.ServiceStartWait, name));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(waiting.IsCompleted);

        first.Lock.Dispose();
        var second = Assert.IsType<InstanceLockAcquired>((await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Value);
        Assert.False(second.WasAbandoned);
        second.Lock.Dispose();
    }

    [WindowsElevatedFact]
    public void AWait_StillEndsHeld_WhenTheHolderKeepsIt()
    {
        var name = TestName();
        var first = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        try
        {
            Assert.IsType<InstanceLockHeld>(AgentInstanceLock.TryAcquire(TimeSpan.FromMilliseconds(300), name).Value);
        }
        finally
        {
            first.Lock.Dispose();
        }
    }

    [WindowsElevatedFact]
    public async Task ReleasedFromAnotherThread_AfterAnAwait()
    {
        var name = TestName();
        var acquired = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        await Task.Yield();
        await Task.Run(acquired.Lock.Dispose);

        var again = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        again.Lock.Dispose();
    }

    [WindowsElevatedFact]
    public void AbandonedByADeadHolder_IsAcquired_WithWasAbandoned()
    {
        var name = TestName();
        Mutex? kept = null;
        var holder = new Thread(() =>
        {
            // Owned, then the thread ends without releasing it. The handle stays open so the mutex outlives the thread.
            kept = MutexAcl.Create(initiallyOwned: true, name, out _, AgentInstanceLock.RestrictedSecurity());
        });
        holder.Start();
        holder.Join();

        try
        {
            var acquired = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
            Assert.True(acquired.WasAbandoned);
            acquired.Lock.Dispose();
        }
        finally
        {
            kept?.Dispose();
        }
    }

    [WindowsElevatedFact(SkipAsLocalSystem = true)]
    public void ExistingMutex_NotOwnedBySystemOrAdministrators_IsRefusedAsUntrusted()
    {
        // Skipped as LocalSystem (see the attribute): the "squatter" below would be owned by SYSTEM, which is trusted.
        var user = WindowsIdentity.GetCurrent().User!;
        var name = TestName();
        var security = new MutexSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
        using var squatter = MutexAcl.Create(initiallyOwned: false, name, out _, security);

        var refused = Assert.IsType<InstanceLockUntrusted>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        Assert.Contains(name, refused.Reason, StringComparison.Ordinal);
        Assert.Contains("isn't owned by SYSTEM or Administrators", refused.Reason, StringComparison.Ordinal);
    }

    [WindowsElevatedFact]
    public void ExistingObject_ThatIsNotAMutex_IsRefusedAsUntrusted()
    {
        var name = TestName();
        using var squatter = new EventWaitHandle(false, EventResetMode.ManualReset, name);

        var refused = Assert.IsType<InstanceLockUntrusted>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        Assert.Contains("isn't a mutex", refused.Reason, StringComparison.Ordinal);
    }

    [WindowsElevatedFact]
    public void TheMutex_GrantsOnlySystemAndAdministrators_OwnedByAdministrators()
    {
        var name = TestName();
        var acquired = Assert.IsType<InstanceLockAcquired>(AgentInstanceLock.TryAcquire(TimeSpan.Zero, name).Value);
        try
        {
            using var opened = MutexAcl.OpenExisting(name, MutexRights.ReadPermissions);
            var security = opened.GetAccessControl();
            Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), security.GetOwner(typeof(SecurityIdentifier)));
            var allowed = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<MutexAccessRule>()
                .Select(r => (SecurityIdentifier)r.IdentityReference).ToHashSet();
            Assert.Equal(
                new HashSet<SecurityIdentifier>
                {
                    new(WellKnownSidType.LocalSystemSid, null),
                    new(WellKnownSidType.BuiltinAdministratorsSid, null),
                },
                allowed);
        }
        finally
        {
            acquired.Lock.Dispose();
        }
    }

    [Fact]
    public void TheProductionName_IsGlobal() =>
        Assert.Equal(@"Global\HyperVolume.Agent", AgentInstanceLock.MutexName);
}
