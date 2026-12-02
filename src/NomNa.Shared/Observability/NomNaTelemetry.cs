using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace NomNa.Shared.Observability;

/// <summary>
/// Centralized OpenTelemetry tracing and metrics instrumentation primitives for NomNa.
/// Provides shared ActivitySource and Meter instances across Application, Infrastructure, and WebAPI layers.
/// </summary>
public static class NomNaTelemetry
{
    public const string ServiceName = "NomNa.WebAPI";
    public const string ServiceVersion = "1.0.0";
    public const string ActivitySourceName = "NomNa";
    public const string MeterName = "NomNa";

    /// <summary>
    /// Distributed tracing source for custom NomNa spans (MediatR requests, SignalR operations, background flushes).
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, ServiceVersion);

    /// <summary>
    /// Metrics meter exporting custom counters, gauges, and histograms via Prometheus and OTLP.
    /// </summary>
    public static readonly Meter Meter = new(MeterName, ServiceVersion);

    private static readonly UpDownCounter<long> SignalRActiveConnections = Meter.CreateUpDownCounter<long>(
        name: "nomna.signalr.connections.active",
        unit: "{connection}",
        description: "Current number of active SignalR connections on this server instance.");

    private static readonly Counter<long> SignalRInvocations = Meter.CreateCounter<long>(
        name: "nomna.signalr.invocations.total",
        unit: "{invocation}",
        description: "Total number of SignalR hub method invocations.");

    private static readonly Counter<long> SignalRRateLimited = Meter.CreateCounter<long>(
        name: "nomna.signalr.rate_limited.total",
        unit: "{request}",
        description: "Total number of SignalR hub invocations rejected by rate limiting.");

    private static readonly Counter<long> HttpRateLimited = Meter.CreateCounter<long>(
        name: "nomna.http.rate_limited.total",
        unit: "{request}",
        description: "Total number of HTTP requests rejected by rate limiting.");

    private static readonly Counter<long> MediatRRequests = Meter.CreateCounter<long>(
        name: "nomna.mediatr.requests.total",
        unit: "{request}",
        description: "Total number of MediatR commands and queries processed.");

    private static readonly Histogram<double> MediatRRequestDurationMs = Meter.CreateHistogram<double>(
        name: "nomna.mediatr.request.duration",
        unit: "ms",
        description: "Duration of MediatR command and query execution in milliseconds.");

    private static readonly Counter<long> CacheLookups = Meter.CreateCounter<long>(
        name: "nomna.cache.lookups.total",
        unit: "{lookup}",
        description: "Total number of in-memory cache lookups partitioned by cache name and outcome.");

    private static readonly Counter<long> CoalescerChannelsFlushed = Meter.CreateCounter<long>(
        name: "nomna.coalescer.channels_flushed.total",
        unit: "{channel}",
        description: "Total number of channel last-message metadata updates flushed in coalesced batches.");

    public static void RecordSignalRConnectionOpened() => SignalRActiveConnections.Add(1);

    public static void RecordSignalRConnectionClosed() => SignalRActiveConnections.Add(-1);

    public static void RecordSignalRInvocation(string methodName, bool allowed)
    {
        SignalRInvocations.Add(1,
            new KeyValuePair<string, object?>("method", methodName),
            new KeyValuePair<string, object?>("allowed", allowed));

        if (!allowed)
        {
            SignalRRateLimited.Add(1, new KeyValuePair<string, object?>("method", methodName));
        }
    }

    public static void RecordHttpRateLimited(string path)
    {
        HttpRateLimited.Add(1, new KeyValuePair<string, object?>("path", path));
    }

    public static void RecordMediatRRequest(string requestName, string outcome, double elapsedMs)
    {
        var tags = new TagList
        {
            { "request", requestName },
            { "outcome", outcome }
        };

        MediatRRequests.Add(1, tags);
        MediatRRequestDurationMs.Record(elapsedMs, tags);
    }

    public static void RecordCacheLookup(string cacheName, bool isHit)
    {
        CacheLookups.Add(1,
            new KeyValuePair<string, object?>("cache", cacheName),
            new KeyValuePair<string, object?>("result", isHit ? "hit" : "miss"));
    }

    public static void RecordCoalescerFlush(int channelCount)
    {
        if (channelCount > 0)
        {
            CoalescerChannelsFlushed.Add(channelCount);
        }
    }
}
