using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.Rules;

namespace HyperVolume.Csi.Ocfs2.Kubernetes;

/// <summary>What this node publishes in its Lease (plan 07 D11, per-node Lease).</summary>
public sealed record NodeLeaseState(string NodeName, Guid VmId, long AppliedGeneration, bool Ready, IReadOnlyDictionary<string, long> Sizes);

public sealed record LeaseApiFailure(string Reason);

public sealed record LeasesRead(IReadOnlyDictionary<string, PeerLease> ByNodeName);

public union LeaseListResult(LeasesRead, LeaseApiFailure);

public sealed record LeasePublished;

public union LeasePublishResult(LeasePublished, LeaseApiFailure);

/// <summary>The OCFS2 nodes' Leases in the release namespace (coordination.k8s.io/v1).</summary>
public interface INodeLeases
{
    Task<LeaseListResult> ListAsync(CancellationToken cancellationToken);

    Task<LeasePublishResult> PublishAsync(NodeLeaseState state, CancellationToken cancellationToken);
}

public sealed record LeaseMeta(
    string? Name,
    [property: JsonPropertyName("namespace")] string? Namespace,
    Dictionary<string, string>? Labels,
    Dictionary<string, string>? Annotations,
    string? ResourceVersion);

public sealed record LeaseSpec(string? HolderIdentity, int? LeaseDurationSeconds, string? RenewTime);

public sealed record LeaseObject(LeaseMeta? Metadata, LeaseSpec? Spec)
{
    public string ApiVersion { get; init; } = "coordination.k8s.io/v1";

    public string Kind { get; init; } = "Lease";
}

public sealed record LeaseList(IReadOnlyList<LeaseObject>? Items);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LeaseObject))]
[JsonSerializable(typeof(LeaseList))]
public sealed partial class LeaseJsonContext : JsonSerializerContext;

/// <summary>
/// The OCFS2 driver's own small Lease client (the existing <c>KubernetesApi</c> is unchanged), over the same in-cluster
/// configuration: the service account token (re-read every minute and on a 401), the cluster CA, no proxy.
/// </summary>
public sealed class KubernetesNodeLeases : INodeLeases, IDisposable
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(40);

    private readonly HttpClient? _http;
    private readonly Uri? _server;
    private readonly string _tokenPath;
    private readonly string _namespace;
    private readonly TimeProvider _time;
    private readonly string? _notInCluster;

    public KubernetesNodeLeases(Uri server, string tokenPath, HttpMessageHandler handler, string @namespace, TimeProvider time)
    {
        _server = server;
        _tokenPath = tokenPath;
        _namespace = @namespace;
        _time = time;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
    }

    private KubernetesNodeLeases(string reason, string @namespace, TimeProvider time)
    {
        _notInCluster = reason;
        _tokenPath = "";
        _namespace = @namespace;
        _time = time;
    }

    public static KubernetesNodeLeases InCluster(string? @namespace, TimeProvider time)
    {
        var ns = string.IsNullOrEmpty(@namespace) ? "hypervolume-system" : @namespace;
        var server = KubernetesApi.ServerAddress(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"), Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT"));
        if (server is null || !File.Exists(KubernetesApi.DefaultTokenPath))
        {
            return new KubernetesNodeLeases("not running in a Kubernetes pod", ns, time);
        }

        try
        {
            var ca = new X509Certificate2Collection();
            ca.ImportFromPemFile(KubernetesApi.DefaultCaPath);
            return new KubernetesNodeLeases(server, KubernetesApi.DefaultTokenPath, KubernetesApi.CreateHandler(ca), ns, time);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return new KubernetesNodeLeases($"the service account CA can't be read: {e.Message}", ns, time);
        }
    }

    public async Task<LeaseListResult> ListAsync(CancellationToken cancellationToken)
    {
        var path = $"apis/coordination.k8s.io/v1/namespaces/{Uri.EscapeDataString(_namespace)}/leases?labelSelector="
            + Uri.EscapeDataString($"{NodeLeaseNames.Label}={NodeLeaseNames.LabelValue}");
        var (status, body, failure) = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (status != HttpStatusCode.OK)
        {
            return new LeaseApiFailure($"GET leases: HTTP {(int)status}");
        }

        try
        {
            var list = JsonSerializer.Deserialize(body, LeaseJsonContext.Default.LeaseList);
            var byNode = new Dictionary<string, PeerLease>(StringComparer.Ordinal);
            foreach (var item in list?.Items ?? [])
            {
                if (ToPeer(item) is { } peer)
                {
                    byNode[peer.NodeName] = peer;
                }
            }

            return new LeasesRead(byNode);
        }
        catch (JsonException e)
        {
            return new LeaseApiFailure($"GET leases: unreadable response: {e.Message}");
        }
    }

    public async Task<LeasePublishResult> PublishAsync(NodeLeaseState state, CancellationToken cancellationToken)
    {
        var name = NodeLeaseNames.For(state.NodeName);
        var basePath = $"apis/coordination.k8s.io/v1/namespaces/{Uri.EscapeDataString(_namespace)}/leases";
        var (status, body, failure) = await SendAsync(HttpMethod.Get, $"{basePath}/{name}", null, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        string? resourceVersion = null;
        if (status == HttpStatusCode.OK)
        {
            try
            {
                resourceVersion = JsonSerializer.Deserialize(body, LeaseJsonContext.Default.LeaseObject)?.Metadata?.ResourceVersion;
            }
            catch (JsonException e)
            {
                return new LeaseApiFailure($"GET lease {name}: unreadable response: {e.Message}");
            }
        }
        else if (status != HttpStatusCode.NotFound)
        {
            return new LeaseApiFailure($"GET lease {name}: HTTP {(int)status}");
        }

        var lease = Build(name, state, resourceVersion);
        var payload = JsonSerializer.SerializeToUtf8Bytes(lease, LeaseJsonContext.Default.LeaseObject);
        var (writeStatus, _, writeFailure) = resourceVersion is null
            ? await SendAsync(HttpMethod.Post, basePath, payload, cancellationToken).ConfigureAwait(false)
            : await SendAsync(HttpMethod.Put, $"{basePath}/{name}", payload, cancellationToken).ConfigureAwait(false);
        if (writeFailure is not null)
        {
            return writeFailure;
        }

        return writeStatus is HttpStatusCode.OK or HttpStatusCode.Created
            ? new LeasePublished()
            : new LeaseApiFailure($"{(resourceVersion is null ? "POST" : "PUT")} lease {name}: HTTP {(int)writeStatus}");
    }

    public LeaseObject Build(string name, NodeLeaseState state, string? resourceVersion) => new(
        new LeaseMeta(
            name,
            _namespace,
            new Dictionary<string, string> { [NodeLeaseNames.Label] = NodeLeaseNames.LabelValue, ["app.kubernetes.io/name"] = "hypervolume-ocfs2" },
            new Dictionary<string, string>
            {
                [NodeLeaseNames.AppliedGeneration] = state.AppliedGeneration.ToString(CultureInfo.InvariantCulture),
                [NodeLeaseNames.VmId] = state.VmId.ToString("D"),
                [NodeLeaseNames.Ready] = state.Ready ? "true" : "false",
                [NodeLeaseNames.Sizes] = NodeLeaseNames.FormatSizes(state.Sizes),
                [NodeLeaseNames.NodeName] = state.NodeName,
            },
            resourceVersion),
        new LeaseSpec(state.NodeName, (int)LeaseDuration.TotalSeconds, _time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)));

    public static PeerLease? ToPeer(LeaseObject lease)
    {
        var annotations = lease.Metadata?.Annotations;
        if (annotations is null || !annotations.TryGetValue(NodeLeaseNames.NodeName, out var nodeName))
        {
            return null;
        }

        // Only the Lease with this node's own name speaks for it (one Lease per node name, whoever wrote others).
        if (lease.Metadata?.Name != NodeLeaseNames.For(nodeName))
        {
            return null;
        }

        var generation = annotations.TryGetValue(NodeLeaseNames.AppliedGeneration, out var g)
            && long.TryParse(g, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        DateTimeOffset? renewed = DateTimeOffset.TryParse(lease.Spec?.RenewTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var r) ? r : null;
        Guid? vmId = annotations.TryGetValue(NodeLeaseNames.VmId, out var v) && Guid.TryParseExact(v, "D", out var parsedVm) ? parsedVm : null;
        return new PeerLease(
            nodeName,
            vmId,
            generation,
            annotations.TryGetValue(NodeLeaseNames.Ready, out var ready) && ready == "true",
            NodeLeaseNames.ParseSizes(annotations.GetValueOrDefault(NodeLeaseNames.Sizes)),
            renewed);
    }

    private async Task<(HttpStatusCode Status, byte[] Body, LeaseApiFailure? Failure)> SendAsync(HttpMethod method, string path, byte[]? body, CancellationToken cancellationToken)
    {
        if (_http is null || _server is null)
        {
            return (0, [], new LeaseApiFailure(_notInCluster ?? "not in a cluster"));
        }

        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, new Uri(_server, path));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", (await File.ReadAllTextAsync(_tokenPath, cancellationToken).ConfigureAwait(false)).Trim());
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (body is not null)
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }

                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    continue;
                }

                return (response.StatusCode, bytes, null);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return (0, [], new LeaseApiFailure($"{method.Method} /{path}: {e.Message}"));
        }
    }

    public void Dispose() => _http?.Dispose();
}

/// <summary>Kubernetes events on this node's Node object (throttled per reason and message), counted in the metrics.</summary>
public interface IOcfs2Events
{
    void Report(string reason, string message, bool warning = true);
}

public sealed class Ocfs2Events(KubernetesApi api, string? nodeName, string? @namespace, Ocfs2Metrics metrics, TimeProvider time, ILogger<Ocfs2Events> logger) : IOcfs2Events
{
    public static readonly TimeSpan Throttle = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _sent = new(StringComparer.Ordinal);

    public void Report(string reason, string message, bool warning = true)
    {
        var now = time.GetUtcNow();
        var key = reason + "\n" + message;
        if (_sent.TryGetValue(key, out var last) && now - last < Throttle)
        {
            return;
        }

        _sent[key] = now;
        metrics.RecordEvent(reason);
        if (warning)
        {
            logger.LogWarning("Event {Reason}: {Message}", reason, message);
        }
        else
        {
            logger.LogInformation("Event {Reason}: {Message}", reason, message);
        }

        if (string.IsNullOrEmpty(nodeName))
        {
            return;
        }

        var stamp = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var kubernetesEvent = new KubernetesEvent(
            new KubernetesEventMeta("hypervolume-ocfs2.", string.IsNullOrEmpty(@namespace) ? "default" : @namespace),
            new KubernetesObjectReference("v1", "Node", nodeName, null),
            reason,
            message.Length > 1000 ? message[..1000] : message,
            warning ? "Warning" : "Normal",
            new KubernetesEventSource(Ocfs2Driver.Component, nodeName),
            Ocfs2Driver.Name,
            nodeName,
            stamp,
            stamp,
            1);
        _ = Task.Run(async () =>
        {
            if ((await api.CreateEventAsync(kubernetesEvent, CancellationToken.None).ConfigureAwait(false)).Value is KubernetesApiFailure failure)
            {
                logger.LogDebug("Event {Reason} not sent: {Failure}", reason, failure.Reason);
            }
        });
    }
}

/// <summary>Event reasons of the OCFS2 driver (bounded: metric label).</summary>
public static class Ocfs2EventReasons
{
    public const string NotReady = "Ocfs2NotReady";
    public const string Ready = "Ocfs2Ready";
    public const string Preflight = "Ocfs2PreflightFailed";
    public const string Registration = "Ocfs2RegistrationRefused";
    public const string RecordSeed = "Ocfs2RecordDiffersFromHelm";
    public const string NumbersRunningOut = "Ocfs2NodeNumbersRunningOut";
    public const string Barrier = "Ocfs2JoinBarrier";
    public const string Leave = "Ocfs2Leave";
    public const string NoFreeSlots = "Ocfs2NoFreeScsiSlots";
    public const string SlotsExhausted = "Ocfs2VolumeSlotsExhausted";
    public const string Orphan = "Ocfs2OrphanedVolume";
    public const string Format = "Ocfs2FormatRefused";
}
