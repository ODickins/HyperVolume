using System.Diagnostics;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Hosting;

/// <summary>
/// Logs each CSI call's method, status and duration, and records them in <see cref="CsiMetrics"/>. Never the request or response: CSI requests carry
/// <c>secrets</c> maps (fields marked <c>csi_secret</c>), and a message's ToString() would print them.
/// </summary>
public sealed class CallLoggingInterceptor(ILogger<CallLoggingInterceptor> logger, CsiMetrics metrics) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await continuation(request, context);
            Record(context, StatusCode.OK, started);
            logger.LogDebug("CSI {Method} OK in {ElapsedMs} ms", context.Method, ElapsedMs(started));
            return response;
        }
        catch (RpcException e)
        {
            Record(context, e.StatusCode, started);
            var level = e.StatusCode == StatusCode.Unimplemented ? LogLevel.Debug : LogLevel.Information;
            logger.Log(level, "CSI {Method} {StatusCode} in {ElapsedMs} ms: {Detail}", context.Method, e.StatusCode, ElapsedMs(started), e.Status.Detail);
            throw;
        }
        catch (Exception e)
        {
            Record(context, StatusCode.Unknown, started);
            logger.LogError(e, "CSI {Method} failed unexpectedly in {ElapsedMs} ms", context.Method, ElapsedMs(started));
            throw;
        }
    }

    /// <summary>The method label: the CSI method's name (a bounded set), never anything from the request.</summary>
    private void Record(ServerCallContext context, StatusCode code, long started)
    {
        var method = context.Method;
        var slash = method.LastIndexOf('/');
        metrics.RecordRpc(slash >= 0 ? method[(slash + 1)..] : method, code.ToString(), Stopwatch.GetElapsedTime(started));
    }

    private static long ElapsedMs(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
