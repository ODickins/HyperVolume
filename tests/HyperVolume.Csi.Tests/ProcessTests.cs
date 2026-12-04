extern alias driver;

using System.Diagnostics;
using System.Text.Json;
using Csi.V1;
using driver::HyperVolume.Csi.Hosting;

namespace HyperVolume.Csi.Tests;

/// <summary>The driver as a real process: JSON logs on stdout, exit codes, and SIGTERM.</summary>
public sealed class ProcessTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public async Task Sigterm_StopsCleanly_WithJsonLogsOnStdout()
    {
        var socketPath = _folder.File("csi.sock");
        using var process = Start("--mode", "resizer", "--endpoint", $"unix://{socketPath}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        try
        {
            using var channel = RunningDriver.ChannelTo(socketPath);
            await WaitUntilAnsweringAsync(new Identity.IdentityClient(channel));

            using (var kill = Process.Start("kill", ["-TERM", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
            {
                await kill.WaitForExitAsync();
                Assert.Equal(0, kill.ExitCode);
            }

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }

        Assert.Equal(0, process.ExitCode);
        var lines = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var entries = lines.Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Contains(entries, e => e.GetProperty("Message").GetString()!.StartsWith("Serving CSI on", StringComparison.Ordinal));
        Assert.Contains(entries, e => e.GetProperty("Message").GetString() == "Application is shutting down...");
        Assert.All(entries, e => Assert.True(e.TryGetProperty("LogLevel", out _)));
    }

    [LinuxFact]
    public async Task InvalidSettings_ExitWith1_AndSayWhy()
    {
        using var process = Start("--mode", "node");
        var stderr = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, process.ExitCode);
        Assert.Contains("--key-file is required in node mode", await stderr, StringComparison.Ordinal);
    }

    private static Process Start(params string[] args)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(typeof(CsiApp).Assembly.Location);
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("HYPERVOLUME_CSI_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name);
        }

        // Tests run in parallel: no shared /readyz port unless a test asks for one.
        if (!args.Contains("--http-port"))
        {
            info.Environment["HYPERVOLUME_CSI_HTTPPORT"] = "0";
        }

        return Process.Start(info)!;
    }

    private static async Task WaitUntilAnsweringAsync(Identity.IdentityClient identity)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                if ((await identity.ProbeAsync(new ProbeRequest())).Ready == true)
                {
                    return;
                }
            }
            catch (Grpc.Core.RpcException) when (DateTime.UtcNow < deadline)
            {
            }

            await Task.Delay(100);
        }
    }
}
