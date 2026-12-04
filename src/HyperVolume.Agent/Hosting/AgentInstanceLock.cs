using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperVolume.Agent.Hosting;

/// <summary>This process now holds the instance lock. <paramref name="WasAbandoned"/>: a previous holder ended without releasing it.</summary>
public sealed record InstanceLockAcquired(AgentInstanceLock Lock, bool WasAbandoned);

/// <summary>Another live agent on this host holds the instance lock.</summary>
public sealed record InstanceLockHeld;

/// <summary>
/// An object with the lock's name exists that the agent can't trust or open (not a mutex, not owned by SYSTEM or
/// Administrators, or its DACL excludes us): another program may be blocking the agent. Never treated as free.
/// </summary>
public sealed record InstanceLockUntrusted(string Reason);

public union InstanceLockResult(InstanceLockAcquired, InstanceLockHeld, InstanceLockUntrusted);

/// <summary>
/// One agent per host: a named mutex (<see cref="MutexName"/>) taken before anything else starts and held until the
/// agent stops. Two agents on one host would always collide (the AF_HYPERV service GUID, the same VMs), whatever
/// settings each uses, so it is host-wide. <c>Global\</c> so it spans the service (session 0) and an admin's console.
/// <para>
/// The mutex is created with an explicit DACL (SYSTEM + BUILTIN\Administrators full control, nothing else; owner
/// Administrators), so the service and an elevated console can each open the other's. An existing object of that name
/// is trusted only if it is a mutex owned by SYSTEM or Administrators: <c>SeCreateGlobalPrivilege</c> is only checked
/// outside session 0, so a non-admin session-0 process could pre-create the name.
/// </para>
/// <para>
/// Mutexes are thread-affine and the host's continuations run on any thread, so the mutex is taken, held and released
/// on a dedicated thread; <see cref="Dispose"/> (from any thread) tells it to release.
/// </para>
/// </summary>
public sealed class AgentInstanceLock : IDisposable
{
    public const string MutexName = @"Global\HyperVolume.Agent";

    /// <summary>
    /// How long a start under the Service Control Manager waits for the lock. The SCM reports the old service
    /// STOPPED before its process has finished tearing down and released the lock, so a start issued right after
    /// (<c>Restart-Service</c>, the MSI's StartServices after a MajorUpgrade) would otherwise be refused. A console
    /// <c>run</c> doesn't wait.
    /// </summary>
    public static readonly TimeSpan ServiceStartWait = TimeSpan.FromSeconds(10);

    private readonly string _name;
    private readonly TimeSpan _wait;
    private readonly Thread _holder;
    private readonly ManualResetEventSlim _decided = new();
    private readonly ManualResetEventSlim _release = new();
    private InstanceLockResult _outcome = new InstanceLockHeld();
    private ExceptionDispatchInfo? _failure;
    private int _disposed;

    private AgentInstanceLock(string name, TimeSpan wait)
    {
        _name = name;
        _wait = wait;
        _holder = new Thread(Hold) { IsBackground = true, Name = "HyperVolume instance lock" };
    }

    /// <summary>Takes the lock, waiting up to <paramref name="wait"/> for a holder to release it. Throws only for an unexpected failure.</summary>
    /// <param name="wait">Zero (console <c>run</c>) or <see cref="ServiceStartWait"/> (under the SCM).</param>
    /// <param name="name">The mutex name; tests pass their own so a running service doesn't interfere.</param>
    public static InstanceLockResult TryAcquire(TimeSpan wait, string name = MutexName)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        var instanceLock = new AgentInstanceLock(name, wait);
        instanceLock._holder.Start();
        instanceLock._decided.Wait();
        if (instanceLock._failure is { } failure)
        {
            instanceLock.Dispose();
            failure.Throw();
        }

        if (instanceLock._outcome is not InstanceLockAcquired)
        {
            instanceLock.Dispose();
        }

        return instanceLock._outcome;
    }

    /// <summary>The security the mutex is created with: SYSTEM + BUILTIN\Administrators full control, protected, owner Administrators.</summary>
    internal static MutexSecurity RestrictedSecurity()
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new MutexSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(administrators);
        security.AddAccessRule(new MutexAccessRule(system, MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(administrators, MutexRights.FullControl, AccessControlType.Allow));
        return security;
    }

    /// <summary>Releases the lock (on its holder thread) and waits for that.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _release.Set();
        if (_holder.IsAlive)
        {
            _holder.Join();
        }

        _release.Dispose();
        _decided.Dispose();
    }

    private void Hold()
    {
        Mutex? mutex = null;
        try
        {
            if (Open(out mutex) is { } refusal)
            {
                Decide(refusal);
                return;
            }

            bool acquired;
            var abandoned = false;
            try
            {
                acquired = mutex!.WaitOne(_wait);
            }
            catch (AbandonedMutexException)
            {
                // The previous holder died without releasing it; this thread owns it now.
                acquired = true;
                abandoned = true;
            }

            if (!acquired)
            {
                Decide(new InstanceLockHeld());
                return;
            }

            Decide(new InstanceLockAcquired(this, abandoned));
            _release.Wait();
            mutex!.ReleaseMutex();
        }
        catch (Exception ex) when (!_decided.IsSet)
        {
            _failure = ExceptionDispatchInfo.Capture(ex);
            _decided.Set();
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    /// <summary>Creates or opens the mutex; a refusal when an object of that name exists that can't be trusted or opened.</summary>
    private InstanceLockUntrusted? Open(out Mutex? mutex)
    {
        mutex = null;
        try
        {
            mutex = MutexAcl.Create(initiallyOwned: false, _name, out var createdNew, RestrictedSecurity());
            if (createdNew)
            {
                return null;
            }

            var owner = mutex.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is not null
                && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            {
                return null;
            }

            return new InstanceLockUntrusted(
                $"an object named {_name} exists and isn't owned by SYSTEM or Administrators (owner {NameOf(owner)}); another program may be blocking the agent.");
        }
        catch (UnauthorizedAccessException)
        {
            return new InstanceLockUntrusted(
                $"an object named {_name} exists and this account can't open it (its permissions exclude SYSTEM or Administrators); another program may be blocking the agent.");
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return new InstanceLockUntrusted($"an object named {_name} exists and isn't a mutex; another program may be blocking the agent.");
        }
    }

    private void Decide(InstanceLockResult outcome)
    {
        _outcome = outcome;
        _decided.Set();
    }

    private static string NameOf(SecurityIdentifier? sid)
    {
        if (sid is null)
        {
            return "unknown";
        }

        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            // IdentityNotMappedException, or a lookup that failed: the SID is enough.
            return sid.Value;
        }
    }
}
