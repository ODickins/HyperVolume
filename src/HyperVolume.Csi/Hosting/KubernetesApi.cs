using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Csi.Hosting;

/// <summary>The fields of a core/v1 <c>Node</c> the driver reads (everything else is ignored).</summary>
public sealed record KubernetesNode(KubernetesObjectMeta? Metadata, KubernetesNodeStatus? Status);

public sealed record KubernetesObjectMeta(string? Name, string? Uid);

public sealed record KubernetesNodeStatus(IReadOnlyList<string>? VolumesInUse);

/// <summary>The fields of a core/v1 <c>PersistentVolume</c> the driver reads: who claims it.</summary>
public sealed record KubernetesPersistentVolume(KubernetesObjectMeta? Metadata, KubernetesPersistentVolumeSpec? Spec);

public sealed record KubernetesPersistentVolumeSpec(KubernetesClaimReference? ClaimRef);

/// <summary>A PV's <c>spec.claimRef</c>: the PVC bound to it.</summary>
public sealed record KubernetesClaimReference([property: JsonPropertyName("namespace")] string? Namespace, string? Name, string? Uid);

/// <summary>A core/v1 <c>Event</c> as the driver writes it (only the fields it sets; nulls are omitted).</summary>
public sealed record KubernetesEvent(
    KubernetesEventMeta Metadata,
    KubernetesObjectReference InvolvedObject,
    string Reason,
    string Message,
    string Type,
    KubernetesEventSource Source,
    string ReportingComponent,
    string ReportingInstance,
    string FirstTimestamp,
    string LastTimestamp,
    int Count)
{
    public string ApiVersion => "v1";

    public string Kind => "Event";
}

public sealed record KubernetesEventMeta(string GenerateName, [property: JsonPropertyName("namespace")] string Namespace);

/// <param name="Namespace">Set for a namespaced object (a PVC): <c>kubectl describe</c> matches events on it, and an event
/// without it never shows there. Null (omitted) for cluster-scoped objects (Node, PV).</param>
public sealed record KubernetesObjectReference(string ApiVersion, string Kind, string Name, string? Uid, string? Namespace = null);

public sealed record KubernetesEventSource(string Component, string Host);

/// <summary>The API server's <c>Status</c> body on a failed request (only its message is used).</summary>
public sealed record KubernetesStatus(string? Message);

/// <summary>The request couldn't be made, or the API server refused it. <see cref="Reason"/> never holds the token.</summary>
public sealed record KubernetesApiFailure(string Reason, HttpStatusCode? Status = null);

public sealed record KubernetesEventCreated;

public union KubernetesNodeRead(KubernetesNode, KubernetesApiFailure);

public union KubernetesPersistentVolumeRead(KubernetesPersistentVolume, KubernetesApiFailure);

public union KubernetesEventCreate(KubernetesEventCreated, KubernetesApiFailure);

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KubernetesNode))]
[JsonSerializable(typeof(KubernetesPersistentVolume))]
[JsonSerializable(typeof(KubernetesEvent))]
[JsonSerializable(typeof(KubernetesStatus))]
public sealed partial class KubernetesJsonContext : JsonSerializerContext;

/// <summary>
/// The driver's own minimal Kubernetes API client (the official KubernetesClient isn't Native AOT compatible): the
/// in-cluster config only, and only the calls the driver makes: <c>GET /api/v1/nodes/{name}</c> (orphan check, Node
/// events' UID), <c>GET /api/v1/persistentvolumes/{name}</c> (the PVC a refused expansion's event goes to) and
/// <c>POST /api/v1/namespaces/{ns}/events</c>. The server certificate is validated
/// against the service account's CA alone (never the system store). The bearer token is re-read from its file when the
/// cached copy is older than <see cref="TokenMaxAge"/> and once after a 401 (bound service account tokens rotate).
/// <b>The token is never logged</b>, nor put in any failure reason; this class logs nothing at all.
/// </summary>
public sealed class KubernetesApi : IDisposable
{
    public const string ServiceAccountDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";
    public static readonly string DefaultTokenPath = Path.Combine(ServiceAccountDirectory, "token");
    public static readonly string DefaultCaPath = Path.Combine(ServiceAccountDirectory, "ca.crt");

    /// <summary>How long a token read from the file is used before the file is read again.</summary>
    public static readonly TimeSpan TokenMaxAge = TimeSpan.FromMinutes(1);

    /// <summary>Each request's own timeout (the caller's token can end it sooner).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private const int MaxTokenBytes = 64 * 1024;
    private const int MaxStatusMessageLength = 300;

    private readonly HttpClient? _http;
    private readonly Uri? _server;
    private readonly string _tokenPath;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly Lock _gate = new();
    private string? _token;
    private DateTimeOffset _tokenReadAt;

    /// <param name="server">The API server's base address (<c>https://host:port/</c>).</param>
    /// <param name="handler">The HTTP handler (production: <see cref="CreateHandler"/>; tests: a fake). Owned.</param>
    public KubernetesApi(Uri server, string tokenPath, HttpMessageHandler handler, TimeProvider time, TimeSpan? timeout = null)
    {
        _server = server;
        _tokenPath = tokenPath;
        _time = time;
        _timeout = timeout ?? DefaultTimeout;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private KubernetesApi(string notInClusterReason)
    {
        NotInClusterReason = notInClusterReason;
        _tokenPath = "";
        _time = TimeProvider.System;
    }

    /// <summary>Why there is no API server to talk to (not running in a pod), or null when there is.</summary>
    public string? NotInClusterReason { get; }

    /// <summary>A client that always reports <paramref name="reason"/> as not in a cluster.</summary>
    public static KubernetesApi NotInCluster(string reason) => new(reason);

    /// <summary>
    /// The in-cluster config, as kubelet gives it to every pod: <c>KUBERNETES_SERVICE_HOST</c> /
    /// <c>KUBERNETES_SERVICE_PORT</c> and the service account's token and CA. Anything missing → not in a cluster
    /// (decided once: the files are mounted before the container starts).
    /// </summary>
    public static KubernetesApi InCluster(TimeProvider time) => InCluster(
        Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"),
        Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT"),
        DefaultTokenPath,
        DefaultCaPath,
        time);

    public static KubernetesApi InCluster(string? host, string? port, string tokenPath, string caPath, TimeProvider time)
    {
        if (ServerAddress(host, port) is not { } server)
        {
            return NotInCluster("not running in a Kubernetes pod (no KUBERNETES_SERVICE_HOST/KUBERNETES_SERVICE_PORT)");
        }

        if (!File.Exists(tokenPath))
        {
            return NotInCluster("not running in a Kubernetes pod (no service account token)");
        }

        X509Certificate2Collection ca;
        try
        {
            ca = LoadPem(caPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return NotInCluster($"the service account CA {caPath} can't be read: {e.Message}");
        }

        if (ca.Count == 0)
        {
            return NotInCluster($"the service account CA {caPath} holds no certificate");
        }

        return new KubernetesApi(server, tokenPath, CreateHandler(ca), time);
    }

    /// <summary><c>https://host:port/</c>, brackets around an IPv6 host; null when either is missing or the port isn't one.</summary>
    public static Uri? ServerAddress(string? host, string? port)
    {
        if (string.IsNullOrWhiteSpace(host) || !ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
        {
            return null;
        }

        host = host.Trim();
        if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('['))
        {
            host = $"[{host}]";
        }

        return Uri.TryCreate($"https://{host}:{number.ToString(CultureInfo.InvariantCulture)}/", UriKind.Absolute, out var uri) ? uri : null;
    }

    /// <summary>The production handler: TLS validated against <paramref name="ca"/> only (custom root trust, no revocation check).</summary>
    public static SocketsHttpHandler CreateHandler(X509Certificate2Collection ca) => new()
    {
        SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = ChainPolicy(ca) },
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseProxy = false,
        AllowAutoRedirect = false,
    };

    /// <summary>Trust only the given roots: the service account CA, never the system store.</summary>
    public static X509ChainPolicy ChainPolicy(X509Certificate2Collection ca)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.AddRange(ca);
        return policy;
    }

    private static X509Certificate2Collection LoadPem(string path)
    {
        var collection = new X509Certificate2Collection();
        collection.ImportFromPemFile(path);
        return collection;
    }

    /// <summary><c>GET /api/v1/nodes/{name}</c>.</summary>
    public async Task<KubernetesNodeRead> GetNodeAsync(string name, CancellationToken cancellationToken)
    {
        var path = "api/v1/nodes/" + Uri.EscapeDataString(name);
        var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        if (response.Failure is { } failure)
        {
            return failure;
        }

        try
        {
            return JsonSerializer.Deserialize(response.Body, KubernetesJsonContext.Default.KubernetesNode) is { } node
                ? node
                : new KubernetesApiFailure($"GET /{path}: empty response");
        }
        catch (JsonException e)
        {
            return new KubernetesApiFailure($"GET /{path}: unreadable response: {e.Message}");
        }
    }

    /// <summary><c>GET /api/v1/persistentvolumes/{name}</c>.</summary>
    public async Task<KubernetesPersistentVolumeRead> GetPersistentVolumeAsync(string name, CancellationToken cancellationToken)
    {
        var path = "api/v1/persistentvolumes/" + Uri.EscapeDataString(name);
        var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
        if (response.Failure is { } failure)
        {
            return failure;
        }

        try
        {
            return JsonSerializer.Deserialize(response.Body, KubernetesJsonContext.Default.KubernetesPersistentVolume) is { } pv
                ? pv
                : new KubernetesApiFailure($"GET /{path}: empty response");
        }
        catch (JsonException e)
        {
            return new KubernetesApiFailure($"GET /{path}: unreadable response: {e.Message}");
        }
    }

    /// <summary><c>POST /api/v1/namespaces/{namespace}/events</c>.</summary>
    public async Task<KubernetesEventCreate> CreateEventAsync(KubernetesEvent kubernetesEvent, CancellationToken cancellationToken)
    {
        var path = $"api/v1/namespaces/{Uri.EscapeDataString(kubernetesEvent.Metadata.Namespace)}/events";
        var body = JsonSerializer.SerializeToUtf8Bytes(kubernetesEvent, KubernetesJsonContext.Default.KubernetesEvent);
        var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken).ConfigureAwait(false);
        return response.Failure is { } failure ? failure : new KubernetesEventCreated();
    }

    private readonly record struct Response(byte[] Body, KubernetesApiFailure? Failure);

    private async Task<Response> SendAsync(HttpMethod method, string path, byte[]? body, CancellationToken cancellationToken)
    {
        var what = $"{method.Method} /{path}";
        if (_http is null || _server is null)
        {
            return new Response([], new KubernetesApiFailure($"{what}: {NotInClusterReason}"));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                if (Token(forceRead: attempt > 0) is not { } token)
                {
                    return new Response([], new KubernetesApiFailure($"{what}: the service account token {_tokenPath} can't be read or is empty"));
                }

                using var request = new HttpRequestMessage(method, new Uri(_server, path));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (body is not null)
                {
                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return new Response(bytes, null);
                }

                // A rotated token: read the file again and retry once.
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    continue;
                }

                return new Response([], new KubernetesApiFailure(
                    $"{what}: HTTP {(int)response.StatusCode} ({response.StatusCode}){StatusMessage(bytes)}", response.StatusCode));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Response([], new KubernetesApiFailure($"{what}: no answer within {_timeout.TotalSeconds:0} s"));
        }
        catch (HttpRequestException e)
        {
            // "The SSL connection could not be established, see inner exception": the inner one says why.
            var detail = e.InnerException is { } inner ? $"{e.Message} ({inner.Message})" : e.Message;
            return new Response([], new KubernetesApiFailure($"{what}: {detail}"));
        }
    }

    private static string StatusMessage(byte[] body)
    {
        try
        {
            var message = JsonSerializer.Deserialize(body, KubernetesJsonContext.Default.KubernetesStatus)?.Message;
            if (string.IsNullOrWhiteSpace(message))
            {
                return "";
            }

            return ": " + (message.Length > MaxStatusMessageLength ? message[..MaxStatusMessageLength] + "..." : message);
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>The cached token, read again when it is older than <see cref="TokenMaxAge"/> or <paramref name="forceRead"/>. Null when unreadable or empty.</summary>
    private string? Token(bool forceRead)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!forceRead && _token is not null && now - _tokenReadAt < TokenMaxAge)
            {
                return _token;
            }

            try
            {
                var info = new FileInfo(_tokenPath);
                var token = info.Exists && info.Length <= MaxTokenBytes ? File.ReadAllText(_tokenPath).Trim() : "";
                _token = token.Length == 0 ? null : token;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _token = null;
            }

            _tokenReadAt = now;
            return _token;
        }
    }

    public void Dispose() => _http?.Dispose();
}
