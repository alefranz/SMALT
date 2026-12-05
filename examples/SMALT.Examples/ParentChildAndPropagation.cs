using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples.Inspection
{
    public class ParentChildAndPropagation
    {
        [Fact]
        public void NestedActivityCapturesParentTraceAndSpanIds()
        {
            const string sourceName = "SMALT.Examples.Inspection.ParentChild";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            using (var parentActivity = source.StartActivity("Checkout", ActivityKind.Server))
            {
                using (var childActivity = source.StartActivity("ChargePayment", ActivityKind.Client))
                {
                    childActivity?.SetTag("payment.provider", "card");
                }
            }

            var parent = Assert.Single(telemetry.Activities, span => span.OperationName == "Checkout");
            var child = Assert.Single(telemetry.Activities, span => span.OperationName == "ChargePayment");

            Assert.Equal(ActivityKind.Server, parent.Kind);
            Assert.Equal(ActivityKind.Client, child.Kind);
            Assert.Equal(parent.TraceId, child.TraceId);
            Assert.Equal(parent.SpanId, child.ParentSpanId);
        }

        [Fact]
        public void ExplicitIncomingActivityContextPropagatesTraceAndParentSpanIds()
        {
            const string sourceName = "SMALT.Examples.Inspection.Propagation";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            var incomingTraceId = ActivityTraceId.CreateRandom();
            var incomingSpanId = ActivitySpanId.CreateRandom();
            var incomingContext = new ActivityContext(
                incomingTraceId,
                incomingSpanId,
                ActivityTraceFlags.Recorded,
                isRemote: true);

            using (var activity = source.StartActivity("HandleOrder", ActivityKind.Server, incomingContext))
            {
                activity?.SetTag("order.id", 42);
            }

            var span = Assert.Single(telemetry.Activities);
            Assert.Equal("HandleOrder", span.OperationName);
            Assert.Equal(ActivityKind.Server, span.Kind);
            Assert.Equal(incomingTraceId, span.TraceId);
            Assert.Equal(incomingSpanId, span.ParentSpanId);
            Assert.NotEqual(incomingSpanId, span.SpanId);
        }
    }
}
