using System.Diagnostics;
using Serilog.Context;

namespace NomNa.WebAPI.Middleware;

/// <summary>
/// Propagates the OpenTelemetry TraceId as X-Correlation-ID for every HTTP request,
/// enriching Serilog LogContext and distributed tracing activities with CorrelationId and ClientIp.
/// </summary>
public class CorrelationIdMiddleware
{
    public const string CorrelationIdHeader = "X-Correlation-ID";
    public const string TraceIdHeader = "X-Trace-ID";
    public const string CorrelationIdItemKey = "CorrelationId";

    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var traceId = Activity.Current?.TraceId.ToString();
        var correlationId = !string.IsNullOrEmpty(traceId) ? traceId : Guid.NewGuid().ToString("N");
        var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        context.TraceIdentifier = correlationId;
        context.Items[CorrelationIdItemKey] = correlationId;

        Activity.Current?.SetTag("correlation.id", correlationId);
        Activity.Current?.SetTag("client.address", clientIp);

        context.Response.OnStarting(() =>
        {
            context.Response.Headers[CorrelationIdHeader] = correlationId;
            if (!string.IsNullOrEmpty(traceId))
            {
                context.Response.Headers[TraceIdHeader] = traceId;
            }

            return Task.CompletedTask;
        });

        using (LogContext.PushProperty("CorrelationId", correlationId))
        using (LogContext.PushProperty("ClientIp", clientIp))
        {
            await _next(context);
        }
    }
}
