using NomNa.Shared.Observability;
using Npgsql;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace NomNa.WebAPI.Observability;

/// <summary>
/// Configures structured logging (Serilog) and OpenTelemetry distributed tracing/metrics
/// with Prometheus scraping and optional OTLP push for Grafana Cloud or local collectors.
/// </summary>
public static class ObservabilityExtensions
{
    public static IHostBuilder UseNomNaSerilog(this IHostBuilder hostBuilder)
    {
        return hostBuilder.UseSerilog((context, services, loggerConfig) =>
        {
            var env = context.HostingEnvironment;
            var config = context.Configuration;
            var useJsonConsole = env.IsProduction() || config.GetValue<bool>("Observability:JsonConsole");

            loggerConfig
                .ReadFrom.Configuration(config)
                .ReadFrom.Services(services)
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
                .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", NomNaTelemetry.ServiceName)
                .Enrich.WithProperty("Environment", env.EnvironmentName);

            if (useJsonConsole)
            {
                loggerConfig.WriteTo.Console(new RenderedCompactJsonFormatter());
            }
            else
            {
                loggerConfig.WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{CorrelationId}] {Message:lj}{NewLine}{Exception}");
            }

            var otlpEndpoint = ResolveOtlpEndpoint(config);
            var otlpProtocol = config["OTEL_EXPORTER_OTLP_PROTOCOL"] ?? config["Observability:OtlpProtocol"];
            var otlpHeaders = config["OTEL_EXPORTER_OTLP_HEADERS"] ?? config["Observability:OtlpHeaders"];
            if (!string.IsNullOrWhiteSpace(otlpEndpoint))
            {
                loggerConfig.WriteTo.OpenTelemetry(options =>
                {
                    var isHttpProtobuf = string.Equals(otlpProtocol, "http/protobuf", StringComparison.OrdinalIgnoreCase);
                    options.Protocol = isHttpProtobuf
                        ? Serilog.Sinks.OpenTelemetry.OtlpProtocol.HttpProtobuf
                        : Serilog.Sinks.OpenTelemetry.OtlpProtocol.Grpc;
                    options.Endpoint = isHttpProtobuf
                        ? AppendSignalPath(otlpEndpoint, "/v1/logs")
                        : otlpEndpoint;
                    options.ResourceAttributes = new Dictionary<string, object>
                    {
                        ["service.name"] = NomNaTelemetry.ServiceName,
                        ["service.version"] = NomNaTelemetry.ServiceVersion,
                        ["deployment.environment"] = env.EnvironmentName
                    };

                    var headers = ParseOtlpHeaders(otlpHeaders);
                    if (headers.Count > 0)
                    {
                        options.Headers = headers;
                    }
                });
            }
        });
    }

    public static IServiceCollection AddNomNaObservability(
        this IServiceCollection services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        var otlpEndpoint = ResolveOtlpEndpoint(configuration);
        var otlpProtocol = configuration["OTEL_EXPORTER_OTLP_PROTOCOL"] ?? configuration["Observability:OtlpProtocol"];
        var otlpHeaders = configuration["OTEL_EXPORTER_OTLP_HEADERS"] ?? configuration["Observability:OtlpHeaders"];

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(NomNaTelemetry.ServiceName, serviceVersion: NomNaTelemetry.ServiceVersion)
                .AddAttributes(new Dictionary<string, object>
                {
                    ["deployment.environment"] = environment.EnvironmentName
                }))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(NomNaTelemetry.ActivitySourceName)
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        options.RecordException = true;
                        options.Filter = httpContext => !IsTelemetryNoisePath(httpContext.Request.Path);
                    })
                    .AddHttpClientInstrumentation()
                    .AddNpgsql();

                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                {
                    tracing.AddOtlpExporter(options => ConfigureOtlpExporter(options, otlpEndpoint, otlpProtocol, otlpHeaders, "/v1/traces"));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(NomNaTelemetry.MeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddPrometheusExporter();

                if (!string.IsNullOrWhiteSpace(otlpEndpoint))
                {
                    metrics.AddOtlpExporter(options => ConfigureOtlpExporter(options, otlpEndpoint, otlpProtocol, otlpHeaders, "/v1/metrics"));
                }
            });

        return services;
    }

    public static IApplicationBuilder UseNomNaRequestLogging(this IApplicationBuilder app)
    {
        return app.UseSerilogRequestLogging(options =>
        {
            options.GetLevel = (httpContext, elapsed, ex) =>
            {
                if (ex != null || httpContext.Response.StatusCode >= 500)
                {
                    return LogEventLevel.Error;
                }

                if (IsTelemetryNoisePath(httpContext.Request.Path))
                {
                    return LogEventLevel.Verbose;
                }

                if (httpContext.Response.StatusCode >= 400 || elapsed >= 500)
                {
                    return LogEventLevel.Warning;
                }

                return LogEventLevel.Information;
            };

            options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
            {
                diagnosticContext.Set("ClientIp", httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                diagnosticContext.Set("CorrelationId", httpContext.TraceIdentifier);

                if (httpContext.User?.Identity?.IsAuthenticated == true)
                {
                    var userId = httpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                        ?? httpContext.User.FindFirst("sub")?.Value;
                    if (!string.IsNullOrEmpty(userId))
                    {
                        diagnosticContext.Set("UserId", userId);
                    }
                }
            };
        });
    }

    public static WebApplication MapNomNaObservabilityEndpoints(this WebApplication app)
    {
        var otlpEndpoint = ResolveOtlpEndpoint(app.Configuration);
        if (app.Environment.IsDevelopment() &&
            !string.IsNullOrWhiteSpace(otlpEndpoint) &&
            Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var uri) &&
            !uri.IsLoopback)
        {
            app.Logger.LogWarning(
                "Remote OTLP endpoint ({OtlpHost}) is active in Development. Before running k6/load tests, override with Observability__OtlpEnabled=false or Observability__OtlpEndpoint=http://localhost:4317 to avoid burning cloud quota.",
                uri.Host);
        }

        var prometheusEnabled = app.Configuration.GetValue<bool?>("Observability:Prometheus:Enabled")
            ?? app.Environment.IsDevelopment();

        if (!prometheusEnabled)
        {
            return app;
        }

        var scrapeToken = app.Configuration["Observability:Prometheus:ScrapeToken"];
        if (!string.IsNullOrWhiteSpace(scrapeToken))
        {
            app.UseWhen(
                ctx => ctx.Request.Path.StartsWithSegments("/metrics"),
                branch => branch.Use(async (ctx, next) =>
                {
                    var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault();
                    if (authHeader != $"Bearer {scrapeToken}")
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return;
                    }

                    await next();
                }));
        }

        app.MapPrometheusScrapingEndpoint("/metrics");
        return app;
    }

    public static bool IsTelemetryNoisePath(PathString path)
    {
        return path.StartsWithSegments("/health") ||
               path.StartsWithSegments("/metrics");
    }

    private static string? ResolveOtlpEndpoint(IConfiguration configuration)
    {
        var enabled = configuration.GetValue<bool?>("Observability:OtlpEnabled") ?? true;
        if (!enabled)
        {
            return null;
        }

        return configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]
            ?? configuration["Observability:OtlpEndpoint"];
    }

    private static void ConfigureOtlpExporter(
        OtlpExporterOptions options,
        string endpoint,
        string? protocol,
        string? rawHeaders,
        string signalPath)
    {
        var isHttpProtobuf = string.Equals(protocol, "http/protobuf", StringComparison.OrdinalIgnoreCase);
        if (isHttpProtobuf)
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint = new Uri(AppendSignalPath(endpoint, signalPath));
        }
        else
        {
            options.Endpoint = new Uri(endpoint);
        }

        if (!string.IsNullOrWhiteSpace(rawHeaders))
        {
            options.Headers = rawHeaders;
        }
    }

    private static string AppendSignalPath(string baseEndpoint, string signalPath)
    {
        return baseEndpoint.EndsWith(signalPath, StringComparison.OrdinalIgnoreCase)
            ? baseEndpoint
            : $"{baseEndpoint.TrimEnd('/')}{signalPath}";
    }

    private static Dictionary<string, string> ParseOtlpHeaders(string? rawHeaders)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawHeaders))
        {
            return result;
        }

        foreach (var pair in rawHeaders.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0 && idx < pair.Length - 1)
            {
                var key = pair[..idx].Trim();
                var value = Uri.UnescapeDataString(pair[(idx + 1)..].Trim());
                result[key] = value;
            }
        }

        return result;
    }
}
