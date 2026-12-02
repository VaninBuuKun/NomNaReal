using System.Diagnostics.Metrics;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging;
using Moq;
using NomNa.Application.Common.Behaviors;
using NomNa.Application.Common.Interfaces;
using NomNa.Application.Common.Models;
using NomNa.Shared.Observability;

namespace NomNa.Application.UnitTests;

/// <summary>
/// Unit tests for <see cref="LoggingBehavior{TRequest, TResponse}"/> verifying structured logging,
/// Result outcome tracking, exception rethrowing, and OpenTelemetry metrics recording.
/// </summary>
public class LoggingBehaviorTests
{
    public record TestQuery(string SecretPassword) : IRequest<Result<string>>;
    public record TestVoidCommand() : IRequest<Result>;

    [Fact]
    public async Task Handle_WhenRequestSucceeds_LogsInformationWithoutLeakingSecretsAndRecordsSuccessMetric()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.SetupGet(x => x.UserId).Returns(userId);

        var loggerMock = new Mock<ILogger<LoggingBehavior<TestQuery, Result<string>>>>();
        var behavior = new LoggingBehavior<TestQuery, Result<string>>(loggerMock.Object, currentUserMock.Object);

        var recordedRequests = new List<(string Request, string Outcome)>();
        using var meterListener = CreateMediatRMetricsListener(recordedRequests);

        // Act
        var result = await behavior.Handle(
            new TestQuery("TopSecret123!"),
            _ => Task.FromResult(Result<string>.Success("ok")),
            CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("ok");

        recordedRequests.Should().Contain(x => x.Request == nameof(TestQuery) && x.Outcome == "success");

        loggerMock.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) =>
                    string.Format("{0}", v).Contains(nameof(TestQuery)) &&
                    string.Format("{0}", v).Contains(userId.ToString()) &&
                    !string.Format("{0}", v).Contains("TopSecret123!")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task Handle_WhenRequestReturnsBusinessFailure_RecordsFailureOutcomeWithoutThrowing()
    {
        // Arrange
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.SetupGet(x => x.UserId).Returns((Guid?)null);

        var loggerMock = new Mock<ILogger<LoggingBehavior<TestVoidCommand, Result>>>();
        var behavior = new LoggingBehavior<TestVoidCommand, Result>(loggerMock.Object, currentUserMock.Object);

        var recordedRequests = new List<(string Request, string Outcome)>();
        using var meterListener = CreateMediatRMetricsListener(recordedRequests);

        // Act
        var result = await behavior.Handle(
            new TestVoidCommand(),
            _ => Task.FromResult(Result.Failure(Error.Forbidden("Server.Forbidden", "Access denied"))),
            CancellationToken.None);

        // Assert
        result.IsFailure.Should().BeTrue();
        recordedRequests.Should().Contain(x => x.Request == nameof(TestVoidCommand) && x.Outcome == "failure");

        loggerMock.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) =>
                    string.Format("{0}", v).Contains("Server.Forbidden") &&
                    string.Format("{0}", v).Contains("anonymous")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task Handle_WhenHandlerThrowsException_LogsErrorRecordsExceptionMetricAndRethrows()
    {
        // Arrange
        var currentUserMock = new Mock<ICurrentUserService>();
        var loggerMock = new Mock<ILogger<LoggingBehavior<TestQuery, Result<string>>>>();
        var behavior = new LoggingBehavior<TestQuery, Result<string>>(loggerMock.Object, currentUserMock.Object);

        var recordedRequests = new List<(string Request, string Outcome)>();
        using var meterListener = CreateMediatRMetricsListener(recordedRequests);

        // Act
        var act = () => behavior.Handle(
            new TestQuery("secret"),
            _ => throw new InvalidOperationException("Database timeout"),
            CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Database timeout");
        recordedRequests.Should().Contain(x => x.Request == nameof(TestQuery) && x.Outcome == "exception");

        loggerMock.Verify(
            x => x.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => string.Format("{0}", v).Contains(nameof(TestQuery))),
                It.IsAny<InvalidOperationException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    private static MeterListener CreateMediatRMetricsListener(List<(string Request, string Outcome)> recordedRequests)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == NomNaTelemetry.MeterName &&
                    instrument.Name == "nomna.mediatr.requests.total")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? req = null;
            string? outcome = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "request") req = tag.Value?.ToString();
                if (tag.Key == "outcome") outcome = tag.Value?.ToString();
            }

            if (req != null && outcome != null)
            {
                recordedRequests.Add((req, outcome));
            }
        });

        listener.Start();
        return listener;
    }
}
