using System;
using System.Diagnostics;
using MELT;
using SMALT;
using Microsoft.Extensions.Logging;
using Xunit;

namespace SMALT.Examples.MeltCorrelation
{
    public class ActivityLogCorrelation
    {
        [Fact]
        public void TheActivityIdsCapturedBySMALT_AppearInTheLogsCapturedByMELT()
        {
            // Arrange: SMALT captures the activity by source name; MELT captures the
            // log entries of the logger the code under test receives.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(SourceName));
            using var loggerFactory = TestLoggerFactory.Create();
            var logger = loggerFactory.CreateLogger<OrderProcessor>();
            using var source = new ActivitySource(SourceName);
            var sut = new OrderProcessor(source, logger);

            // Act
            sut.ProcessOrder("A-1001");

            // Assert — SMALT side: the completed activity is captured with its tag.
            var activity = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", activity.OperationName);
            Assert.Equal("A-1001", activity.Tags["order.id"]);

            // Assert — MELT side: the log entry carries the same identifiers.
            // Correlation holds: the span ids SMALT captured for the activity are
            // exactly the ids the SUT wrote into its log line.
            var logEntry = Assert.Single(loggerFactory.Sink.LogEntries);
            Assert.Equal(typeof(OrderProcessor).FullName, logEntry.LoggerName);
            LoggingAssert.Contains("OrderId", "A-1001", logEntry.Properties);
            LoggingAssert.Contains("TraceId", activity.TraceId.ToString(), logEntry.Properties);
            LoggingAssert.Contains("SpanId", activity.SpanId.ToString(), logEntry.Properties);
        }

        private const string SourceName = "SMALT.Examples.MeltCorrelation";
    }

    public sealed class OrderProcessor
    {
        private readonly ActivitySource _source;
        private readonly ILogger _logger;

        public OrderProcessor(ActivitySource source, ILogger logger)
        {
            _source = source;
            _logger = logger;
        }

        public void ProcessOrder(string orderId)
        {
            using var activity = _source.StartActivity("ProcessOrder");
            if (activity == null)
            {
                return;
            }

            activity.SetTag("order.id", orderId);
            _logger.LogInformation(
                "Processing order {OrderId} (trace {TraceId}, span {SpanId})",
                orderId,
                activity.TraceId.ToString(),
                activity.SpanId.ToString());
            activity.Stop();
        }
    }
}
