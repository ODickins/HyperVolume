using System.Collections;
using System.Security.Cryptography;
using System.Text;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

// test/topology: the OCFS2 driver as the chart runs it (same arguments), with a fake agent and fake o2cb/device layers.
var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(e => KeyValuePair.Create((string)e.Key, (string?)e.Value));
if (Ocfs2OptionsLoader.Load(args, environment).Value is not Ocfs2Options options)
{
    Console.Error.WriteLine("topology host: invalid arguments");
    return 1;
}

var nodeName = options.NodeName ?? Environment.MachineName;
var vmId = new Guid(MD5.HashData(Encoding.UTF8.GetBytes(nodeName)));
var key = File.Exists(options.KeyFile!) ? File.ReadAllText(options.KeyFile!).Trim() : "topology-key";

var model = new FakeAgentModel(TimeProvider.System);
model.AddPool("topology", key);
model.AddVm(vmId, nodeName, "topology");
var socketDir = Directory.CreateTempSubdirectory("hvo-agent").FullName;
await using var server = new FakeAgentServer(model, TimeProvider.System, socketDir);
var socket = server.Listen(vmId);

var locator = new FakeLocator(model, vmId);
var fakeMounter = new FakeMounter();
var configfs = new FakeConfigfs();
var host = new FakeNodeHost(nodeName, options.HostIp ?? "10.0.0.1") { Hostname = nodeName };
host.OnRegister = name => configfs.Mkdir($"cluster/{name}");
host.OnStart = name => { configfs.Mkdir($"cluster/{name}/heartbeat/R"); configfs.Write($"cluster/{name}/heartbeat/R/pid", "1"); };

await using var app = Ocfs2App.Build(options with { HostIp = options.HostIp ?? "10.0.0.1" }, configureServices: services =>
{
    services.Replace(ServiceDescriptor.Singleton<IAgentTransport>(new UnixSocketAgentTransport(socket)));
    services.Replace(ServiceDescriptor.Singleton<IConfigfs>(configfs));
    services.Replace(ServiceDescriptor.Singleton<INodeHost>(host));
    services.Replace(ServiceDescriptor.Singleton<IOcfs2Operations>(new FakeOperations(fakeMounter, locator)));
    services.Replace(ServiceDescriptor.Singleton<IBlockDeviceLocator>(locator));
    services.Replace(ServiceDescriptor.Singleton<IDeviceInspector>(new FakeInspector()));
});
Console.WriteLine($"topology host: node {nodeName}, VM {vmId}, fake agent on {socket}");
await app.RunAsync();
return 0;
