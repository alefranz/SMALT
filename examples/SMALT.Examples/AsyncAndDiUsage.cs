using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;
using SMALT;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SMALT.Examples.AsyncAndDi
{
    public class AsyncAndDiUsage
    {
        // A small "code under test": the activity it works with comes from the
        // caller (here, from the DI container in the second test), so the SUT
        // never knows a collector exists.
        private sealed class OrderService
        {
            private readonly ActivitySource _source;

            public OrderService(ActivitySource source)
            {
                _source = source;
            }

            public async Task ProcessOrderAsync(int orderId)
            {
                using var activity = _source.StartActivity("ProcessOrder");
                activity?.SetTag("order.id", orderId);

                // Work that crosses an await boundary; the tag set after the
                // await is still part of the same completed activity.
                await Task.Delay(10);
                activity?.SetTag("order.state", "shipped");
                activity?.Stop();
            }
        }

        private sealed class OrderMetrics
        {
            private readonly Counter<long> _orders;

            public OrderMetrics(IMeterFactory factory, string meterName)
            {
                _orders = factory.Create(new MeterOptions(meterName))
                    .CreateCounter<long>("orders.processed");
            }

            public void RecordProcessedOrder() => _orders.Add(1);
        }

        [Fact]
        public async Task ActivityIsCapturedEvenWhenItsTagsAreSetAcrossAnAwait()
        {
            const string sourceName = "SMALT.Examples.AsyncAwait";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));

            using var source = new ActivitySource(sourceName);

            var sut = new OrderService(source);

            await sut.ProcessOrderAsync(42);

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
            // The tag set after the await is captured too — the snapshot is
            // taken at stop, which is after the await completed.
            Assert.Equal("shipped", record.Tags["order.state"]);
        }

        [Fact]
        public async Task ActivitiesEmitWhenTheSourceIsResolvedFromDependencyInjection()
        {
            const string sourceName = "SMALT.Examples.DiContainer";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));

            // The code under test receives its ActivitySource from a DI
            // container. SMALT is not part of that container — it listens
            // process-wide to the exact source name.
            var provider = new ServiceCollection()
                .AddSingleton(new ActivitySource(sourceName))
                .AddSingleton<OrderService>()
                .BuildServiceProvider();

            var sut = provider.GetRequiredService<OrderService>();
            await sut.ProcessOrderAsync(7);

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal(7, record.Tags["order.id"]);

            ((IDisposable)provider).Dispose();
        }

        [Fact]
        public void MeasurementsEmitWhenTheMeterComesFromAnInjectedMeterFactory()
        {
            var meterName = $"SMALT.Examples.DiMeterFactory.{Guid.NewGuid():N}";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(meterName));

            using var services = new ServiceCollection()
                .AddMetrics()
                .AddSingleton(provider => new OrderMetrics(
                    provider.GetRequiredService<IMeterFactory>(), meterName))
                .BuildServiceProvider();

            services.GetRequiredService<OrderMetrics>().RecordProcessedOrder();

            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
        }
    }
}
