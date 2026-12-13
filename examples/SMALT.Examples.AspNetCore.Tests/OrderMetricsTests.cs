using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SMALT.Examples.AspNetCore.Tests
{
    // The API collection runs separately, so its host cannot publish a second gauge with this name.
    public sealed class OrderMetricsTests
    {
        [Fact]
        public void QueueDepth_ReportsWaitingOrdersAtEachPull()
        {
            // Use the real queue without a running worker so we control when the order leaves it.
            var queue = Channel.CreateBounded<QueuedOrder>(1);
            using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
            _ = new OrderMetrics(services.GetRequiredService<IMeterFactory>(), queue);
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(OrderMetrics.MeterName));

            var order = new QueuedOrder(new CreateOrderRequest("ORD-5001", "standard", 25m), null);
            Assert.True(queue.Writer.TryWrite(order));
            Assert.Empty(telemetry.Measurements);
            telemetry.PullObservableInstruments();

            Assert.True(queue.Reader.TryRead(out _));
            telemetry.PullObservableInstruments();

            var readings = telemetry.Measurements;
            Assert.All(readings, reading =>
            {
                Assert.Equal("orders.queue.depth", reading.InstrumentName);
                Assert.Equal(typeof(ObservableGauge<int>), reading.InstrumentType);
                Assert.Equal("{order}", reading.Unit);
            });
            Assert.Collection(readings,
                first => Assert.Equal(1, Assert.IsType<int>(first.Value)),
                second => Assert.Equal(0, Assert.IsType<int>(second.Value)));
        }
    }
}
