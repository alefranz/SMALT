using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples.Inspection
{
    public class EventsLinksAndTags
    {
        [Fact]
        public void SpanEventsAndLinksAreCapturedWithTheirCopiedTags()
        {
            const string sourceName = "SMALT.Examples.Inspection.EventsLinks";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            var linkedTraceId = ActivityTraceId.CreateRandom();
            var linkedSpanId = ActivitySpanId.CreateRandom();

            using var activity = source.StartActivity("Checkout");
            activity?.AddEvent(new ActivityEvent(
                "payment.authorized",
                DateTimeOffset.UtcNow,
                new ActivityTagsCollection { ["method"] = "card", ["amount"] = 1990 }));
            activity?.AddException(new InvalidOperationException("insufficient funds"));
            activity?.AddLink(new ActivityLink(
                new ActivityContext(linkedTraceId, linkedSpanId, ActivityTraceFlags.None),
                new ActivityTagsCollection { ["link.reason"] = "correlation" }));
            activity?.Stop();

            var record = Assert.Single(telemetry.Activities);

            var payment = Assert.Single(record.SpanEvents, spanEvent => spanEvent.Name == "payment.authorized");
            Assert.Equal("card", payment.Tags["method"]);
            Assert.Equal(1990, payment.Tags["amount"]);

            // AddException records the event under the name "exception".
            var exception = Assert.Single(record.SpanEvents, spanEvent => spanEvent.Name == "exception");
            Assert.Equal("insufficient funds", exception.Tags["exception.message"]);

            var link = Assert.Single(record.Links);
            Assert.Equal(linkedTraceId, link.Context.TraceId);
            Assert.Equal(linkedSpanId, link.Context.SpanId);
            Assert.Equal("correlation", link.Tags["link.reason"]);
        }

        [Fact]
        public void DuplicateTagKeysCollapseToTheLastValue()
        {
            const string sourceName = "SMALT.Examples.Inspection.Tags";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            using var activity = source.StartActivity("RetryLoop");
            activity?.AddTag("retry.count", 1);
            activity?.AddTag("retry.count", 2);
            activity?.AddTag("retry.reason", "timeout");
            activity?.Stop();

            var record = Assert.Single(telemetry.Activities);
            // The runtime permits the same key twice; the snapshot keeps the last value.
            Assert.Equal(2, record.Tags["retry.count"]);
            Assert.Equal("timeout", record.Tags["retry.reason"]);
        }

        [Fact]
        public void StatusDescriptionAndKindAreCapturedAlongsideRecordedException()
        {
            const string sourceName = "SMALT.Examples.Inspection.StatusAndKind";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            using var activity = source.StartActivity("ChargePayment", ActivityKind.Client);
            activity?.AddException(new InvalidOperationException("insufficient funds"));
            activity?.SetStatus(ActivityStatusCode.Error, "payment declined");
            activity?.Stop();

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal(ActivityKind.Client, record.Kind);
            Assert.Equal(ActivityStatusCode.Error, record.Status);
            Assert.Equal("payment declined", record.StatusDescription);

            var exception = Assert.Single(record.SpanEvents, spanEvent => spanEvent.Name == "exception");
            Assert.Equal("insufficient funds", exception.Tags["exception.message"]);
        }
    }
}
