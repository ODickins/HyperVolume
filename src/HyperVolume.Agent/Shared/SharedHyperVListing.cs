using HyperVolume.Agent.HyperV;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// The shared code's own VM listing (plan 07 D1, D2): a <b>second</b> <see cref="GuardedHyperVHost"/> over its own
/// <see cref="CimHyperVHost"/> (existing classes, new instances), so shared listings never count against the existing
/// guard's stuck-call cap and breaker. Created lazily on first use: an agent without <c>_shared</c> never creates it
/// (no Hyper-V call, no breaker).
/// </summary>
public sealed class SharedHyperVListing(Func<IHyperVHost> create)
{
    private readonly Lazy<IHyperVHost> _host = new(create, LazyThreadSafetyMode.ExecutionAndPublication);

    public IHyperVHost Host => _host.Value;

    /// <summary>The listing host has been created (tests: an idle agent never creates it).</summary>
    public bool Created => _host.IsValueCreated;
}
