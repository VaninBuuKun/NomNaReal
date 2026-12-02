using System.Diagnostics;
using MediatR;
using Microsoft.Extensions.Logging;
using NomNa.Application.Common.Interfaces;
using NomNa.Application.Common.Models;
using NomNa.Shared.Observability;

namespace NomNa.Application.Common.Behaviors;

/// <summary>
/// MediatR pipeline behavior providing structured execution logging, slow-request alerting,
/// OpenTelemetry tracing spans, and request latency metrics without exposing sensitive payload fields.
/// </summary>
public class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    private const double SlowRequestThresholdMs = 500.0;

    private readonly ILogger<LoggingBehavior<TRequest, TResponse>> _logger;
    private readonly ICurrentUserService _currentUserService;

    public LoggingBehavior(
        ILogger<LoggingBehavior<TRequest, TResponse>> logger,
        ICurrentUserService currentUserService)
    {
        _logger = logger;
        _currentUserService = currentUserService;
    }

    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        var requestName = typeof(TRequest).Name;
        var userId = _currentUserService.UserId?.ToString() ?? "anonymous";
        var startTimestamp = Stopwatch.GetTimestamp();

        using var activity = NomNaTelemetry.ActivitySource.HasListeners()
            ? NomNaTelemetry.ActivitySource.StartActivity($"MediatR {requestName}", ActivityKind.Internal)
            : null;
        if (activity is not null)
        {
            activity.SetTag("mediatr.request", requestName);
            activity.SetTag("user.id", userId);
        }

        try
        {
            var response = await next();
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

            if (response is Result result && result.IsFailure)
            {
                activity?.SetTag("mediatr.outcome", "failure");
                activity?.SetTag("mediatr.error.code", result.Error.Code);
                activity?.SetTag("mediatr.error.type", result.Error.Type.ToString());

                NomNaTelemetry.RecordMediatRRequest(requestName, "failure", elapsedMs);

                if (elapsedMs >= SlowRequestThresholdMs)
                {
                    _logger.LogWarning(
                        "Slow MediatR request {RequestName} failed in {ElapsedMs:F1}ms by User {UserId} with {ErrorType} ({ErrorCode})",
                        requestName, elapsedMs, userId, result.Error.Type, result.Error.Code);
                }
                else
                {
                    _logger.LogInformation(
                        "Handled {RequestName} in {ElapsedMs:F1}ms by User {UserId} -> Failure {ErrorType} ({ErrorCode})",
                        requestName, elapsedMs, userId, result.Error.Type, result.Error.Code);
                }

                return response;
            }

            activity?.SetTag("mediatr.outcome", "success");
            NomNaTelemetry.RecordMediatRRequest(requestName, "success", elapsedMs);

            if (elapsedMs >= SlowRequestThresholdMs)
            {
                _logger.LogWarning(
                    "Slow MediatR request {RequestName} completed in {ElapsedMs:F1}ms by User {UserId}",
                    requestName, elapsedMs, userId);
            }
            else
            {
                _logger.LogInformation(
                    "Handled {RequestName} in {ElapsedMs:F1}ms by User {UserId} -> Success",
                    requestName, elapsedMs, userId);
            }

            return response;
        }
        catch (Exception ex)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.SetTag("mediatr.outcome", "exception");
            NomNaTelemetry.RecordMediatRRequest(requestName, "exception", elapsedMs);

            _logger.LogError(
                ex,
                "MediatR request {RequestName} threw unhandled exception after {ElapsedMs:F1}ms for User {UserId}",
                requestName, elapsedMs, userId);

            throw;
        }
    }
}
