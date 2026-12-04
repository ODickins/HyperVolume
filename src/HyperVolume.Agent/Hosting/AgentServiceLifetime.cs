using System.Reflection;
using System.ServiceProcess;
using HyperVolume.Agent.Reconciliation;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Hosting;

/// <summary>
/// The service's lifetime: <see cref="WindowsServiceLifetime"/> plus <c>SERVICE_CONTROL_PRESHUTDOWN</c> (plan 06
/// amendment 4 (a)). At preshutdown, before VMMS saves the VMs whose automatic stop action is Save, the leases they hold
/// are pinned (<see cref="ShutdownLeasePinner"/>, at most <see cref="ShutdownLeasePinner.Budget"/>), then the service
/// stops, which lets the SCM go on with the shutdown. Windows' default preshutdown timeout (3 minutes; the MSI leaves it
/// unchanged) covers the pinning budget (25 s) and the host's shutdown timeout (15 s) that follows.
/// <para>
/// <see cref="ServiceBase"/> has no preshutdown API: the accepted-controls field is extended by reflection before the
/// service starts, and the control arrives through <see cref="OnCustomCommand"/> (ServiceBase passes unknown controls
/// there). If the field isn't found, preshutdown isn't accepted (a Warning at start) and everything else is unchanged.
/// <b>Verify on a Windows host</b>: the service accepts PRESHUTDOWN (<c>sc qc</c>/<c>sc queryex</c>), a reboot pins a
/// Save-action VM's leases, and the shutdown isn't delayed past the timeout.
/// </para>
/// </summary>
public sealed class AgentServiceLifetime : WindowsServiceLifetime
{
    /// <summary><c>SERVICE_CONTROL_PRESHUTDOWN</c>.</summary>
    public const int ServiceControlPreshutdown = 0x0000000F;

    /// <summary><c>SERVICE_ACCEPT_PRESHUTDOWN</c>.</summary>
    public const int ServiceAcceptPreshutdown = 0x00000100;

    private readonly ShutdownLeasePinner _pinner;
    private readonly ILogger<AgentServiceLifetime> _logger;

    public AgentServiceLifetime(
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor,
        IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor,
        ShutdownLeasePinner pinner)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _pinner = pinner;
        _logger = loggerFactory.CreateLogger<AgentServiceLifetime>();
        AcceptsPreshutdown = TryAcceptPreshutdown(this);
        if (!AcceptsPreshutdown)
        {
            _logger.LogWarning("This .NET runtime's ServiceBase couldn't be told to accept PRESHUTDOWN: leases of VMs that Hyper-V saves at a host shutdown are not pinned for it (they are pinned once a listing shows the VM saved)");
        }
    }

    /// <summary>True when the accepted controls now include <see cref="ServiceAcceptPreshutdown"/>.</summary>
    public bool AcceptsPreshutdown { get; }

    /// <summary>Adds <see cref="ServiceAcceptPreshutdown"/> to <see cref="ServiceBase"/>'s accepted controls (before it starts).</summary>
    internal static bool TryAcceptPreshutdown(ServiceBase service)
    {
        if (typeof(ServiceBase).GetField("_acceptedCommands", BindingFlags.Instance | BindingFlags.NonPublic) is not { } field || field.FieldType != typeof(int))
        {
            return false;
        }

        field.SetValue(service, (int)field.GetValue(service)! | ServiceAcceptPreshutdown);
        return true;
    }

    protected override void OnCustomCommand(int command)
    {
        if (command != ServiceControlPreshutdown)
        {
            base.OnCustomCommand(command);
            return;
        }

        _logger.LogInformation("The host is shutting down (PRESHUTDOWN): pinning the leases of VMs whose automatic stop action is Save, then stopping");
        try
        {
            _pinner.PinForShutdownAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Never block the shutdown on it.
            _logger.LogError(ex, "Pinning leases for the host shutdown failed");
        }

        // A service that accepts PRESHUTDOWN must stop itself; the SCM waits for that (or its preshutdown timeout).
        Stop();
    }
}
