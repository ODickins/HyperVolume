using System.Diagnostics;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Hosting;

/// <summary>
/// Logs each CSI call's method, status and duration. Never the request or response: CSI requests carry
/// <c>secrets</c> maps (fields marked <c>csi_secret</c>), and a message's ToString() would print them.
/// </summary>
public sealed class CallLoggingInterceptor(ILogger<CallLoggingInterceptor> logger) : Interceptor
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
            logger.LogDebug("CSI {Method} OK in {ElapsedMs} ms", context.Method, ElapsedMs(started));
            return response;
        }
        catch (RpcException e)
        {
            var level = e.StatusCode == StatusCode.Unimplemented ? LogLevel.Debug : LogLevel.Information;
            logger.Log(level, "CSI {Method} {StatusCode} in {ElapsedMs} ms: {Detail}", context.Method, e.StatusCode, ElapsedMs(started), e.Status.Detail);
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "CSI {Method} failed unexpectedly in {ElapsedMs} ms", context.Method, ElapsedMs(started));
            throw;
        }
    }

    private static long ElapsedMs(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
