using HyperVolume.Csi.FakeAgent;

// A standalone fake agent (Stage 8's csi-sanity harness): one pool, one VM, on one Unix socket, real clock.
//   HyperVolume.Csi.FakeAgent --socket /tmp/hv/agent.sock --key-file /tmp/hv/authKey [--pool default] [--vm-id <uuid>] [--storage-id <uuid>]
// Runs until Ctrl+C or SIGTERM.
var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i + 1 < args.Length; i += 2)
{
    options[args[i]] = args[i + 1];
}

if (!options.TryGetValue("--socket", out var socketPath) || !options.TryGetValue("--key-file", out var keyFile))
{
    Console.Error.WriteLine("Usage: HyperVolume.Csi.FakeAgent --socket <path> --key-file <path> [--pool <name>] [--vm-id <uuid>] [--storage-id <uuid>]");
    return 2;
}

var model = new FakeAgentModel(TimeProvider.System);
if (options.TryGetValue("--storage-id", out var storageId))
{
    model.StorageId = Guid.Parse(storageId);
}

var pool = options.GetValueOrDefault("--pool", "_default");
var vmId = options.TryGetValue("--vm-id", out var vm) ? Guid.Parse(vm) : Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1");
model.AddPool(pool, File.ReadAllText(keyFile).TrimEnd('\n', '\r'));
model.AddVm(vmId, "fake-node", pool);

using var stop = new CancellationTokenSource();
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    stop.Cancel();
});
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

if (File.Exists(socketPath))
{
    File.Delete(socketPath);
}

await using (var server = new FakeAgentServer(model, TimeProvider.System, Path.GetDirectoryName(Path.GetFullPath(socketPath))!))
{
    server.Listen(vmId, socketPath);
    Console.WriteLine($"Fake agent for VM {vmId} (pool {pool}, storage {model.StorageId}) listening on {socketPath}");
    await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}

return 0;
