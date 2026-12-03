extern alias driver;

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Staging;
using HyperVolume.Csi.FakeAgent;
using Microsoft.Extensions.Logging;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests;

/// <summary>Answers each request with what the test says; records what was sent (method, path, bearer token, body).</summary>
public sealed class FakeKubernetesHandler : HttpMessageHandler
{
    public sealed record Sent(string Method, string Path, string? Authorization, string? ContentType, string? Body);

    public ConcurrentQueue<Sent> Requests { get; } = new();

    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}"));

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue(new Sent(
            request.Method.Method,
            request.RequestUri!.AbsolutePath,
            request.Headers.Authorization?.ToString(),
            request.Content?.Headers.ContentType?.MediaType,
            body));
        return await Answer(request, cancellationToken);
    }
}

/// <summary>
/// The driver's own in-cluster Kubernetes client (<see cref="KubernetesApi"/>): in-cluster config, the two requests it
/// makes, the token's re-reads (age and 401), error handling, and that the token never reaches a reason or the log.
/// </summary>
public sealed class KubernetesApiTests : IDisposable
{
    private const string TokenA = "eyJhbGciOiJSUzI1NiJ9.TOKEN-A-7d1e0c";
    private const string TokenB = "eyJhbGciOiJSUzI1NiJ9.TOKEN-B-93ab42";
    private const string NodeJson = """
        {"kind":"Node","apiVersion":"v1","metadata":{"name":"node-1","uid":"0b6f6a8e-uid","labels":{"a":"b"}},
         "spec":{"podCIDR":"10.42.0.0/24"},
         "status":{"volumesInUse":["kubernetes.io/csi/csi.hypervolume.io^s/pvc-a"],"capacity":{"cpu":"2"},"images":[{"names":["x"]}]}}
        """;

    private readonly TempFolder _folder = new();
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly FakeKubernetesHandler _handler = new();
    private readonly string _tokenFile;

    public KubernetesApiTests()
    {
        _tokenFile = _folder.File("token");
        File.WriteAllText(_tokenFile, TokenA + "\n");
    }

    public void Dispose() => _folder.Dispose();

    private KubernetesApi Api(TimeSpan? timeout = null) =>
        new(new Uri("https://10.43.0.1:443/"), _tokenFile, _handler, _clock, timeout);

    // --- in-cluster config ---

    [LinuxTheory]
    [InlineData("10.43.0.1", "443", "https://10.43.0.1/")]
    [InlineData("10.43.0.1", "6443", "https://10.43.0.1:6443/")]
    [InlineData("fd00:43::1", "443", "https://[fd00:43::1]/")]
    [InlineData("[fd00:43::1]", "6443", "https://[fd00:43::1]:6443/")]
    [InlineData("kubernetes.default.svc", "443", "https://kubernetes.default.svc/")]
    public void ServerAddress_FromTheServiceVariables_IPv6InBrackets(string host, string port, string expected) =>
        Assert.Equal(expected, KubernetesApi.ServerAddress(host, port)!.ToString());

    [LinuxTheory]
    [InlineData(null, "443")]
    [InlineData("", "443")]
    [InlineData("10.43.0.1", null)]
    [InlineData("10.43.0.1", "")]
    [InlineData("10.43.0.1", "0")]
    [InlineData("10.43.0.1", "70000")]
    [InlineData("10.43.0.1", "https")]
    public void ServerAddress_MissingOrInvalid_IsNull(string? host, string? port) =>
        Assert.Null(KubernetesApi.ServerAddress(host, port));

    [LinuxFact]
    public void InCluster_NeedsTheVariables_TheTokenAndTheCa()
    {
        var ca = _folder.File("ca.crt");
        using (var noVariables = KubernetesApi.InCluster(null, null, _tokenFile, ca, _clock))
        {
            Assert.Contains("KUBERNETES_SERVICE_HOST", noVariables.NotInClusterReason, StringComparison.Ordinal);
        }

        using (var noToken = KubernetesApi.InCluster("10.43.0.1", "443", _folder.File("missing"), ca, _clock))
        {
            Assert.Contains("no service account token", noToken.NotInClusterReason, StringComparison.Ordinal);
        }

        using (var noCa = KubernetesApi.InCluster("10.43.0.1", "443", _tokenFile, ca, _clock))
        {
            Assert.Contains("CA", noCa.NotInClusterReason, StringComparison.Ordinal);
        }

        using var root = Certificates.Ca("cluster-ca");
        File.WriteAllText(ca, root.ExportCertificatePem());
        using var configured = KubernetesApi.InCluster("10.43.0.1", "443", _tokenFile, ca, _clock);
        Assert.Null(configured.NotInClusterReason);
    }

    [LinuxFact]
    public async Task NotInCluster_FailsEveryRequest_WithoutSendingAnything()
    {
        using var api = KubernetesApi.NotInCluster("not here");
        Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);
    }

    [LinuxFact]
    public void TheServerCertificate_IsTrustedOnlyThroughTheServiceAccountCa()
    {
        using var clusterCa = Certificates.Ca("cluster-ca");
        using var otherCa = Certificates.Ca("other-ca");
        using var server = Certificates.Leaf(clusterCa, "kubernetes");
        using var impostor = Certificates.Leaf(otherCa, "kubernetes");

        var policy = KubernetesApi.ChainPolicy([clusterCa]);
        Assert.Equal(X509ChainTrustMode.CustomRootTrust, policy.TrustMode);

        using (var chain = new X509Chain { ChainPolicy = policy.Clone() })
        {
            Assert.True(chain.Build(server), string.Join(", ", chain.ChainStatus.Select(s => s.StatusInformation)));
        }

        using (var chain = new X509Chain { ChainPolicy = policy.Clone() })
        {
            Assert.False(chain.Build(impostor));
        }

        using var handler = KubernetesApi.CreateHandler([clusterCa]);
        Assert.Equal(X509ChainTrustMode.CustomRootTrust, handler.SslOptions.CertificateChainPolicy!.TrustMode);
        Assert.Single(handler.SslOptions.CertificateChainPolicy.CustomTrustStore);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    // --- nodes get ---

    [LinuxFact]
    public async Task GetNode_SendsTheToken_ReadsNameUidAndVolumesInUse()
    {
        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.OK, NodeJson));
        using var api = Api();

        var node = Assert.IsType<KubernetesNode>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);

        Assert.Equal(("node-1", "0b6f6a8e-uid"), (node.Metadata!.Name, node.Metadata.Uid));
        Assert.Equal(["kubernetes.io/csi/csi.hypervolume.io^s/pvc-a"], node.Status!.VolumesInUse);
        var sent = Assert.Single(_handler.Requests);
        Assert.Equal(("GET", "/api/v1/nodes/node-1", "Bearer " + TokenA, null), (sent.Method, sent.Path, sent.Authorization, sent.Body));
    }

    [LinuxFact]
    public async Task GetNode_NoVolumesInUse_IsEmpty()
    {
        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.OK, """{"metadata":{"name":"node-1","uid":"u"},"status":{}}"""));
        using var api = Api();

        var result = await new KubernetesNodeVolumes("node-1", api).GetVolumesInUseAsync(CancellationToken.None);

        Assert.Empty(Assert.IsType<VolumesInUse>(result.Value).Names);
    }

    [LinuxFact]
    public async Task TheOrphanSource_ReturnsTheNodesVolumesInUse()
    {
        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.OK, NodeJson));
        using var api = Api();

        var result = await new KubernetesNodeVolumes("node-1", api).GetVolumesInUseAsync(CancellationToken.None);

        Assert.Contains("kubernetes.io/csi/csi.hypervolume.io^s/pvc-a", Assert.IsType<VolumesInUse>(result.Value).Names);
    }

    // --- the token ---

    [LinuxFact]
    public async Task TheToken_IsReadAgain_OnceItIsAMinuteOld()
    {
        using var api = Api();
        await api.GetNodeAsync("node-1", CancellationToken.None);
        File.WriteAllText(_tokenFile, TokenB);

        _clock.Advance(TimeSpan.FromSeconds(59));
        await api.GetNodeAsync("node-1", CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await api.GetNodeAsync("node-1", CancellationToken.None);

        Assert.Equal(["Bearer " + TokenA, "Bearer " + TokenA, "Bearer " + TokenB], _handler.Requests.Select(r => r.Authorization));
    }

    [LinuxFact]
    public async Task A401_ReadsTheTokenAgain_AndRetriesOnce()
    {
        using var api = Api();
        await api.GetNodeAsync("node-1", CancellationToken.None);
        File.WriteAllText(_tokenFile, TokenB); // rotated; the cached copy is still fresh
        _handler.Answer = (request, _) => Task.FromResult(FakeKubernetesHandler.Json(
            request.Headers.Authorization!.Parameter == TokenB ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, NodeJson));

        Assert.IsType<KubernetesNode>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);
        Assert.Equal(["Bearer " + TokenA, "Bearer " + TokenA, "Bearer " + TokenB], _handler.Requests.Select(r => r.Authorization));
    }

    [LinuxFact]
    public async Task A401_Twice_IsAFailure_NotALoop()
    {
        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.Unauthorized, """{"kind":"Status","message":"Unauthorized"}"""));
        using var api = Api();

        var failure = Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);

        Assert.Equal(HttpStatusCode.Unauthorized, failure.Status);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [LinuxTheory]
    [InlineData("")]
    [InlineData("  \n")]
    [InlineData(null)]
    public async Task NoUsableToken_IsAFailure_AndNothingIsSent(string? content)
    {
        if (content is null)
        {
            File.Delete(_tokenFile);
        }
        else
        {
            File.WriteAllText(_tokenFile, content);
        }

        using var api = Api();
        var failure = Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);

        Assert.Contains("token", failure.Reason, StringComparison.Ordinal);
        Assert.Empty(_handler.Requests);
    }

    // --- events create ---

    [LinuxFact]
    public async Task TheEventSink_ReadsTheNodeUidOnce_AndPostsTheEvent()
    {
        _handler.Answer = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? FakeKubernetesHandler.Json(HttpStatusCode.OK, NodeJson)
            : FakeKubernetesHandler.Json(HttpStatusCode.Created, """{"kind":"Event"}"""));
        using var api = Api();
        var sink = new KubernetesNodeEvents("node-1", api);
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, 123, TimeSpan.Zero);

        Assert.IsType<NodeEventSent>((await sink.SendAsync(new NodeEvent(NodeEventReasons.OrphanedVolume, "orphan"), now, CancellationToken.None)).Value);
        Assert.IsType<NodeEventSent>((await sink.SendAsync(new NodeEvent(NodeEventReasons.SelfCheckFailed, new string('m', 3000)), now, CancellationToken.None)).Value);

        var sent = _handler.Requests.ToList();
        Assert.Equal(["GET /api/v1/nodes/node-1", "POST /api/v1/namespaces/default/events", "POST /api/v1/namespaces/default/events"],
            sent.Select(r => $"{r.Method} {r.Path}"));
        Assert.All(sent, r => Assert.Equal("Bearer " + TokenA, r.Authorization));
        Assert.Equal("application/json", sent[1].ContentType);

        using var body = JsonDocument.Parse(sent[1].Body!);
        var e = body.RootElement;
        Assert.Equal(
            """{"metadata":{"generateName":"node-1.hypervolume.","namespace":"default"},"involvedObject":{"apiVersion":"v1","kind":"Node","name":"node-1","uid":"0b6f6a8e-uid"},"reason":"OrphanedVolume","message":"orphan","type":"Warning","source":{"component":"csi.hypervolume.io","host":"node-1"},"reportingComponent":"csi.hypervolume.io","reportingInstance":"node-1","firstTimestamp":"2026-12-03T10:00:00Z","lastTimestamp":"2026-12-03T10:00:00Z","count":1,"apiVersion":"v1","kind":"Event"}""",
            sent[1].Body);
        Assert.Equal(1024, JsonDocument.Parse(sent[2].Body!).RootElement.GetProperty("message").GetString()!.Length);
        Assert.Equal(JsonValueKind.Object, e.ValueKind);
    }

    [LinuxFact]
    public async Task TheEventSink_NoUid_OmitsIt()
    {
        var built = KubernetesNodeEvents.Build("node-1", null, new NodeEvent("R", "m"), DateTimeOffset.UnixEpoch);
        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.Created, "{}"));
        using var api = Api();

        Assert.IsType<KubernetesEventCreated>((await api.CreateEventAsync(built, CancellationToken.None)).Value);

        using var body = JsonDocument.Parse(Assert.Single(_handler.Requests).Body!);
        Assert.False(body.RootElement.GetProperty("involvedObject").TryGetProperty("uid", out _));
    }

    [LinuxFact]
    public async Task TheEventSink_ANodeReadFailure_FailsTheEvent_AndIsTriedAgainNextTime()
    {
        var forbidden = true;
        _handler.Answer = (request, _) => Task.FromResult(forbidden
            ? FakeKubernetesHandler.Json(HttpStatusCode.Forbidden, """{"kind":"Status","message":"nodes \"node-1\" is forbidden: User \"system:serviceaccount:x:y\" cannot get resource \"nodes\""}""")
            : FakeKubernetesHandler.Json(request.Method == HttpMethod.Get ? HttpStatusCode.OK : HttpStatusCode.Created, NodeJson));
        using var api = Api();
        var sink = new KubernetesNodeEvents("node-1", api);

        var failed = Assert.IsType<NodeEventFailed>((await sink.SendAsync(new NodeEvent("R", "m"), DateTimeOffset.UnixEpoch, CancellationToken.None)).Value);
        Assert.Contains("403", failed.Reason, StringComparison.Ordinal);
        Assert.Contains("cannot get resource", failed.Reason, StringComparison.Ordinal);

        forbidden = false;
        Assert.IsType<NodeEventSent>((await sink.SendAsync(new NodeEvent("R", "m"), DateTimeOffset.UnixEpoch, CancellationToken.None)).Value);
    }

    // --- errors ---

    [LinuxFact]
    public async Task Errors_AreResults_WithTheStatusAndTheServersMessage()
    {
        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.NotFound, """{"kind":"Status","message":"nodes \"node-9\" not found","reason":"NotFound","code":404}"""));
        using var api = Api();

        var result = await new KubernetesNodeVolumes("node-9", api).GetVolumesInUseAsync(CancellationToken.None);

        var failed = Assert.IsType<NodeLookupFailed>(result.Value);
        Assert.Equal("""reading Node node-9 failed: GET /api/v1/nodes/node-9: HTTP 404 (NotFound): nodes "node-9" not found""", failed.Reason);
    }

    [LinuxFact]
    public async Task Errors_ANonJsonBody_OrAnUnreadableNode_AreFailures()
    {
        _handler.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway</html>") });
        using var api = Api();
        Assert.Equal("GET /api/v1/nodes/node-1: HTTP 502 (BadGateway)",
            Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value).Reason);

        _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.OK, "{\"metadata\": [1, 2"));
        Assert.Contains("unreadable response", Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Errors_ConnectionFailure_IsAResult()
    {
        _handler.Answer = (_, _) => throw new HttpRequestException("Connection refused (10.43.0.1:443)");
        using var api = Api();

        var failure = Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);

        Assert.Equal("GET /api/v1/nodes/node-1: Connection refused (10.43.0.1:443)", failure.Reason);

        _handler.Answer = (_, _) => throw new HttpRequestException(
            "The SSL connection could not be established, see inner exception.",
            new System.Security.Authentication.AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot"));
        Assert.EndsWith("(The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot)",
            Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Errors_NoAnswerInTime_IsATimeout_ButTheCallersCancellationThrows()
    {
        _handler.Answer = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        };
        using var api = Api(TimeSpan.FromMilliseconds(100));

        var failure = Assert.IsType<KubernetesApiFailure>((await api.GetNodeAsync("node-1", CancellationToken.None)).Value);
        Assert.Contains("no answer within", failure.Reason, StringComparison.Ordinal);

        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        using var slow = Api(TimeSpan.FromMinutes(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.GetNodeAsync("node-1", cancelled.Token));
    }

    [LinuxFact]
    public async Task TheNodeName_IsEscapedInThePath()
    {
        using var api = Api();
        await api.GetNodeAsync("a/b c", CancellationToken.None);

        Assert.Equal("/api/v1/nodes/a%2Fb%20c", Assert.Single(_handler.Requests).Path);
    }

    // --- never log the token ---

    [LinuxFact]
    public async Task TheToken_NeverReachesAReason_OrTheLog()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        using var metrics = new CsiMetrics();
        using var api = Api(TimeSpan.FromMilliseconds(100));
        var answers = new Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>>([
            (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.Unauthorized, """{"message":"Unauthorized"}""")),
            (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.Forbidden, """{"message":"forbidden"}""")),
            (_, _) => throw new HttpRequestException("Connection reset"),
            async (_, token) => { await Task.Delay(Timeout.Infinite, token); return null!; },
            (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.OK, "not json")),
        ]);
        var reasons = new List<string>();
        var events = new NodeEvents(new KubernetesNodeEvents("node-1", api), metrics, NodeEventOptions.Default, TimeProvider.System, factory.CreateLogger<NodeEvents>());
        await events.StartAsync(CancellationToken.None);
        try
        {
            while (answers.TryDequeue(out var answer))
            {
                _handler.Answer = answer;
                if ((await api.GetNodeAsync("node-1", CancellationToken.None)).Value is KubernetesApiFailure failure)
                {
                    reasons.Add(failure.Reason);
                }

                if ((await new KubernetesNodeVolumes("node-1", api).GetVolumesInUseAsync(CancellationToken.None)).Value is NodeLookupFailed lookup)
                {
                    reasons.Add(lookup.Reason);
                }
            }

            _handler.Answer = (_, _) => Task.FromResult(FakeKubernetesHandler.Json(HttpStatusCode.Forbidden, """{"message":"forbidden"}"""));
            events.Report(NodeEventReasons.OrphanedVolume, "v", "m");
            await Eventually(() => logs.Everything.Contains("couldn't be sent", StringComparison.Ordinal), "the failure is logged");
        }
        finally
        {
            await events.StopAsync(CancellationToken.None);
            events.Dispose();
        }

        Assert.Equal(10, reasons.Count);
        Assert.All(reasons, r => Assert.DoesNotContain("TOKEN-", r, StringComparison.Ordinal));
        Assert.DoesNotContain("TOKEN-", logs.Everything, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJ", logs.Everything, StringComparison.Ordinal);
    }

    /// <summary>A throwaway CA and leaf certificates for the trust test.</summary>
    private static class Certificates
    {
        public static X509Certificate2 Ca(string name)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        }

        public static X509Certificate2 Leaf(X509Certificate2 issuer, string name)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var serial = RandomNumberGenerator.GetBytes(8);
            using var cert = request.Create(issuer, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(7), serial);
            return cert.CopyWithPrivateKey(key);
        }
    }
}
