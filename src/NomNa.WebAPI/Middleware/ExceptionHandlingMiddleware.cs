using System.Diagnostics;
using System.Net;
using System.Text.Json;
using NomNa.Application.Common.Exceptions;

namespace NomNa.WebAPI.Middleware;

public class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex);
        }
    }

    private Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var statusCode = HttpStatusCode.InternalServerError;
        var correlationId = context.Items[CorrelationIdMiddleware.CorrelationIdItemKey]?.ToString()
            ?? context.TraceIdentifier;
        var traceId = Activity.Current?.TraceId.ToString();
        object response;

        switch (exception)
        {
            case ValidationException valEx:
                statusCode = HttpStatusCode.BadRequest;
                response = new { message = valEx.Message, errors = valEx.Errors, correlationId, traceId };
                break;

            case NotFoundException notFoundEx:
                statusCode = HttpStatusCode.NotFound;
                response = new { message = notFoundEx.Message, correlationId, traceId };
                break;

            case UnauthorizedException unauthEx:
                statusCode = HttpStatusCode.Unauthorized;
                response = new { message = unauthEx.Message, correlationId, traceId };
                break;

            case AppException appEx:
                statusCode = HttpStatusCode.BadRequest;
                response = new { message = appEx.Message, correlationId, traceId };
                break;

            default:
                _logger.LogError(
                    exception,
                    "Unhandled exception for {Method} {Path} (CorrelationId: {CorrelationId}): {Message}",
                    context.Request.Method,
                    context.Request.Path,
                    correlationId,
                    exception.Message);
                statusCode = HttpStatusCode.InternalServerError;
                response = new { message = "An internal server error occurred.", correlationId, traceId };
                break;
        }

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = (int)statusCode;

        return context.Response.WriteAsync(JsonSerializer.Serialize(response));
    }
}
