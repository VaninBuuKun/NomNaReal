using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using NomNa.Application.Common.Interfaces;
using NomNa.Shared.Observability;
using NomNa.WebAPI.Middleware;
using NomNa.WebAPI.Observability;

namespace NomNa.WebAPI.Tests;

/// <summary>
/// Hermetic integration tests verifying reverse-proxy forwarded headers, IP-isolated rate limiting,
/// correlation ID propagation, structured exception payloads, and Prometheus metrics scraping.
/// </summary>
public class ObservabilityAndProxyTests
{
    [Fact]
    public async Task ForwardedHeaders_IsolatesAuthRateLimitPerRealClientIp()
    {
        await using var app = await CreateTestAppAsync();
        using var client = app.GetTestClient();

        // Exhaust the 15 req/min "auth" policy for client A behind a reverse proxy
        for (var i = 0; i < 15; i++)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/test-auth");
            req.Headers.Add("X-Forwarded-For", "203.0.113.10");
            var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 16th request from client A must be rate-limited
        var blockedReq = new HttpRequestMessage(HttpMethod.Get, "/test-auth");
        blockedReq.Headers.Add("X-Forwarded-For", "203.0.113.10");
        var blockedRes = await client.SendAsync(blockedReq);
        blockedRes.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // Spoofed left-most IP with same rightmost proxy IP must still be blocked (ForwardLimit = 1)
        var spoofedReq = new HttpRequestMessage(HttpMethod.Get, "/test-auth");
        spoofedReq.Headers.Add("X-Forwarded-For", "198.51.100.99, 203.0.113.10");
        var spoofedRes = await client.SendAsync(spoofedReq);
        spoofedRes.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // Client B behind the same proxy must remain unaffected
        var clientBReq = new HttpRequestMessage(HttpMethod.Get, "/test-auth");
        clientBReq.Headers.Add("X-Forwarded-For", "203.0.113.20");
        var clientBRes = await client.SendAsync(clientBReq);
        clientBRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CorrelationIdMiddleware_AlwaysUsesTraceIdAndIgnoresClientHeader()
    {
        await using var app = await CreateTestAppAsync();
        using var client = app.GetTestClient();

        // Client-supplied X-Correlation-ID should be ignored in favor of server-generated TraceId
        var customReq = new HttpRequestMessage(HttpMethod.Get, "/test-ok");
        customReq.Headers.Add(CorrelationIdMiddleware.CorrelationIdHeader, "client-spoofed-123");
        var customRes = await client.SendAsync(customReq);

        customRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var correlationId = customRes.Headers.GetValues(CorrelationIdMiddleware.CorrelationIdHeader).Single();
        correlationId.Should().NotBe("client-spoofed-123");
        correlationId.Should().HaveLength(32);

        if (customRes.Headers.TryGetValues(CorrelationIdMiddleware.TraceIdHeader, out var traceIds))
        {
            correlationId.Should().Be(traceIds.Single());
        }

        // Missing header should also generate a clean 32-char ID
        var autoRes = await client.GetAsync("/test-ok");
        autoRes.Headers.TryGetValues(CorrelationIdMiddleware.CorrelationIdHeader, out var generated).Should().BeTrue();
        generated!.Single().Should().HaveLength(32);
    }

    [Fact]
    public async Task ExceptionHandlingMiddleware_IncludesCorrelationIdWithoutLeakingExceptionMessage()
    {
        await using var app = await CreateTestAppAsync();
        using var client = app.GetTestClient();

        var res = await client.GetAsync("/test-boom");

        res.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var headerCorrelationId = res.Headers.GetValues(CorrelationIdMiddleware.CorrelationIdHeader).Single();
        var json = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("correlationId").GetString().Should().Be(headerCorrelationId);
        doc.RootElement.GetProperty("message").GetString().Should().Be("An internal server error occurred.");
        json.Should().NotContain("sensitive internal db failure");
    }

    [Fact]
    public async Task PrometheusMetricsEndpoint_ExposesCustomNomNaTelemetry()
    {
        await using var app = await CreateTestAppAsync();
        using var client = app.GetTestClient();

        NomNaTelemetry.RecordMediatRRequest("TestMetricsQuery", "success", 12.5);
        NomNaTelemetry.RecordCacheLookup("user_profile", isHit: true);

        var metricsRes = await client.GetAsync("/metrics");
        metricsRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await metricsRes.Content.ReadAsStringAsync();
        body.Should().Contain("nomna_mediatr_requests_total");
        body.Should().Contain("nomna_cache_lookups_total");
    }

    [Fact]
    public async Task PrometheusMetricsEndpoint_WhenScrapeTokenConfigured_RequiresBearerToken()
    {
        await using var app = await CreateTestAppAsync(scrapeToken: "secret-scrape-token");
        using var client = app.GetTestClient();

        var unauthorizedRes = await client.GetAsync("/metrics");
        unauthorizedRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var authorizedReq = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        authorizedReq.Headers.Add("Authorization", "Bearer secret-scrape-token");
        var authorizedRes = await client.SendAsync(authorizedReq);
        authorizedRes.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static async Task<WebApplication> CreateTestAppAsync(string? scrapeToken = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders:ForwardLimit"] = "1",
            ["Observability:Prometheus:Enabled"] = "true",
            ["Observability:Prometheus:ScrapeToken"] = scrapeToken
        });

        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new Mock<IUserPresenceTracker>().Object);
        builder.Services.AddSingleton(new Mock<IDistributedRateLimiter>().Object);
        builder.Services.AddWebAPIServices(builder.Configuration, builder.Environment);
        builder.Services.AddNomNaObservability(builder.Configuration, builder.Environment);

        var app = builder.Build();

        app.UseForwardedHeaders();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        app.UseRateLimiter();

        app.MapGet("/test-auth", (HttpContext ctx) => Results.Ok(new { ip = ctx.Connection.RemoteIpAddress?.ToString() }))
            .RequireRateLimiting("auth");

        app.MapGet("/test-ok", (HttpContext ctx) => Results.Ok(new { correlationId = ctx.TraceIdentifier }));
        app.MapGet("/test-boom", () => { throw new InvalidOperationException("sensitive internal db failure"); });
        app.MapNomNaObservabilityEndpoints();

        await app.StartAsync();
        return app;
    }
}
