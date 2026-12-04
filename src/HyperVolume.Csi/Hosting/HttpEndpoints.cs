using System.Text;

namespace HyperVolume.Csi.Hosting;

/// <summary>Whether the driver is ready, and every reason it isn't.</summary>
public sealed record ReadinessReport(bool Ready, IReadOnlyList<string> Reasons)
{
    public static ReadinessReport Ok { get; } = new(true, []);
}

/// <summary>What <c>/readyz</c> asks. Node mode registers <c>Staging/NodeReadiness</c>; resizer mode has none (always ready).</summary>
public interface IReadinessCheck
{
    ReadinessReport Check();
}

/// <summary>
/// The driver's HTTP listener (<c>--http-port</c>, default 9811, pod network; 0 = off): <c>GET /readyz</c> (200 <c>ok</c>,
/// or 503 with one reason per line) and <c>GET /metrics</c> (Prometheus text format). Served only on that port: a request
/// arriving there for anything else is 404, and the CSI socket never serves these paths. Nothing here needs authentication:
/// no response carries a volume name, a path or a key.
/// </summary>
public static class HttpEndpoints
{
    public const string ReadyPath = "/readyz";
    public const string MetricsPath = "/metrics";

    public static void UseHttpEndpoints(this WebApplication app, int port)
    {
        if (port == 0)
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (context.Connection.LocalPort != port)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            switch (request.Path.Value)
            {
                case ReadyPath:
                    var report = context.RequestServices.GetService<IReadinessCheck>()?.Check() ?? ReadinessReport.Ok;
                    context.Response.StatusCode = report.Ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync(report.Ready ? "ok\n" : string.Concat(report.Reasons.Select(r => r + "\n")), Encoding.UTF8).ConfigureAwait(false);
                    return;
                case MetricsPath:
                    var text = context.RequestServices.GetRequiredService<PrometheusExporter>().Render();
                    context.Response.ContentType = PrometheusExporter.ContentType;
                    await context.Response.WriteAsync(text, Encoding.UTF8).ConfigureAwait(false);
                    return;
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
            }
        });
    }
}
