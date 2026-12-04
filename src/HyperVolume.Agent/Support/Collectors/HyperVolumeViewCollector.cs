using HyperVolume.Agent.Support.View;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hypervolume.view</c> → <c>view\</c>: this host's view of the VHDX root (<see cref="HostView"/>): <c>tree.txt</c>,
/// <c>volumes.txt</c>/<c>.json</c>, <c>attachments.json</c>, <c>held-by-this-host.txt</c>/<c>.json</c>,
/// <c>problems.txt</c>. Up to 5 minutes (amendment 3); <c>volumes.json</c> is kept as rows complete, so a timeout keeps
/// the rows already read. Skipped when the root isn't available.
/// </summary>
public sealed class HyperVolumeViewCollector : ISupportCollector
{
    public string Name => "hypervolume.view";

    public TimeSpan Timeout(SupportContext context) => HyperVolumePoolsCollector.Max(context.Options.CollectorTimeout, HyperVolumePoolsCollector.MinimumTimeout);

    public async Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Root.Usable is not { } root)
        {
            output.Skip($"the VHDX root isn't available: {context.Root.Problem}");
            return;
        }

        var scope = await context.VmScopeAsync(cancellationToken).ConfigureAwait(false);
        var now = context.Time.GetUtcNow();
        output.Text("view/tree.txt", HostTree.Render(root, context.HostName, now), keepOnTimeout: true);

        var input = new HostViewInput(root, context.HostName, now, scope, context.HyperV, context.Stat, context.Cluster.Leases, context.Cluster.Reconciler,
            context.Catalog, context.Options.TargetVolumes, context.Facts.Get<ServiceFact>() is { Installed: true } service ? service.State : null,
            context.Facts.Get<ConfigFact>()?.MyHyperVUnavailableSince,
            context.Facts.Get<ConfigFact>()?.Hosts);
        var view = await HostView.BuildAsync(input, rows =>
        {
            output.Document($"view/{VolumesDocument.FileName}", rows, keepOnTimeout: true);
            output.Text("view/volumes.txt", HostViewText.Volumes(rows), keepOnTimeout: true);
        }, cancellationToken).ConfigureAwait(false);

        // Complete by now: kept even if the deadline fires before the collector returns (C8).
        output.Document($"view/{VolumesDocument.FileName}", view.Volumes, keepOnTimeout: true);
        output.Text("view/volumes.txt", HostViewText.Volumes(view.Volumes), keepOnTimeout: true);
        output.Document($"view/{AttachmentsDocument.FileName}", view.Attachments, keepOnTimeout: true);
        output.Document($"view/{HeldByDocument.FileName}", view.HeldBy, keepOnTimeout: true);
        output.Text("view/held-by-this-host.txt", HostViewText.HeldBy(view.HeldBy), keepOnTimeout: true);
        output.Text("view/problems.txt", HostViewText.Problems(context.HostName, now, view.Problems), keepOnTimeout: true);
        output.Fact(view);
    }
}
