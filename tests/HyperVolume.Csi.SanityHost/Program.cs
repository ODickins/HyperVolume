extern alias driver;

using System.Collections;
using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Configuration;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;
using HyperVolume.Csi.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// The real driver in node mode for csi-sanity (test/sanity/run-sanity.sh), with the agent reached over a Unix socket (the
// fake agent's console host) and each attached volume seen as a loop device. Root only.
//   HyperVolume.Csi.SanityHost --agent-socket <path> [--ready-file <path>] <driver options: --endpoint, --key-file, ...>
// --mode node is implied. The driver's own options are validated by the driver's loader. Runs until SIGTERM / Ctrl+C;
// loop devices it created are detached on the way out.
const string Usage = "Usage: HyperVolume.Csi.SanityHost --agent-socket <path> [--ready-file <path>] <driver options (node mode)>";

string? agentSocket = null;
string? readyFile = null;
var driverArgs = new List<string> { "--mode", "node" };
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--agent-socket" when i + 1 < args.Length:
            agentSocket = args[++i];
            break;
        case "--ready-file" when i + 1 < args.Length:
            readyFile = args[++i];
            break;
        default:
            driverArgs.Add(args[i]);
            break;
    }
}

if (agentSocket is null)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(e => KeyValuePair.Create((string)e.Key, (string?)e.Value));
if (CsiOptionsLoader.Load(driverArgs, environment).Value is not CsiOptions options)
{
    var invalid = (CsiOptionsInvalid)CsiOptionsLoader.Load(driverArgs, environment).Value!;
    foreach (var error in invalid.Errors)
    {
        Console.Error.WriteLine($"SanityHost: {error}");
    }

    Console.Error.WriteLine(Usage);
    return 2;
}

await using var app = CsiApp.Build(options, configureServices: services =>
{
    services.AddSingleton<IAgentTransport>(new UnixSocketAgentTransport(agentSocket));
    services.AddSingleton<IBlockDeviceLocator>(sp =>
    {
        var client = sp.GetRequiredService<IAgentClient>();
        return new LoopLocator((vmbusId, lun) => AgentAttachments.At(client, vmbusId, lun));
    });
});

await app.StartAsync();
var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HyperVolume.Csi.SanityHost");
logger.LogInformation("Sanity host: driver on {SocketPath}, fake agent on {AgentSocket}, loop devices for disks", options.SocketPath, agentSocket);

if (readyFile is not null)
{
    // Ready = the readiness loop's last handshake succeeded with an inventory and a storage ID (what NodeGetInfo waits for).
    var cache = app.Services.GetRequiredService<AgentHandshakeCache>();
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    while (!cache.IsReady && !lifetime.ApplicationStopping.IsCancellationRequested)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(200), lifetime.ApplicationStopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    if (cache.IsReady)
    {
        await File.WriteAllTextAsync(readyFile, options.SocketPath);
        logger.LogInformation("Sanity host: agent ready, wrote {ReadyFile}", readyFile);
    }
}

await app.WaitForShutdownAsync();
return 0;

/// <summary>Which volume the agent has attached to this VM at a controller + LUN: the handshake's list, then its size.</summary>
internal static class AgentAttachments
{
    public static LoopTarget? At(IAgentClient client, Guid vmbusId, int lun)
    {
        // IBlockDeviceLocator is synchronous; a blocking call on the thread pool is fine for a test host.
        if (!ErrorMapping.TryGetHandshake(client.HandshakeAsync().GetAwaiter().GetResult(), out var handshake, out _))
        {
            return null;
        }

        var disk = handshake.AttachedDisks.FirstOrDefault(d => d.ControllerVmbusId == vmbusId && d.ControllerLocation == lun);
        if (disk is null)
        {
            return null;
        }

        return ErrorMapping.TryGetReply(client.GetVolumeAsync(disk.Name, null).GetAwaiter().GetResult(), out var info, out _) && info.VirtualSizeBytes is { } size
            ? new LoopTarget(disk.Name, size)
            : null;
    }
}
