using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SMALT.Tests
{
    public sealed class CollectorWaitTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        [Fact]
        public async Task ExistingMatchCompletesSynchronously()
        {
            using var meter = new Meter(Guid.NewGuid().ToString());
            using var collector = TestTelemetryCollector.Create(o => o.ListenToMeter(meter.Name));
            meter.CreateCounter<int>("orders").Add(1);

            var wait = collector.WaitUntilAsync(t => t.Measurements.Count == 1, TimeSpan.Zero);
            Assert.True(wait.IsCompletedSuccessfully);
            await wait;
        }

        [Fact]
        public async Task OnlyMatchingActivityCompletesBothWaiters()
        {
            using var source = new ActivitySource(Guid.NewGuid().ToString());
            using var collector = TestTelemetryCollector.Create(o => o.ListenToActivitySource(source.Name));
            var rechecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool Captured(TestTelemetryCollector telemetry)
            {
                var records = telemetry.Activities;
                if (records.Count > 0)
                {
                    rechecked.TrySetResult();
                }
                return records.Any(a => a.OperationName == "target");
            }

            var first = collector.WaitUntilAsync(Captured, Timeout);
            var second = collector.WaitUntilAsync(Captured, Timeout);
            source.StartActivity("unrelated")?.Stop();
            await rechecked.Task.WaitAsync(Timeout);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);

            source.StartActivity("target")?.Stop();
            await Task.WhenAll(first, second);
        }

        [Fact]
        public async Task MeasurementDuringConditionCheckIsNotMissed()
        {
            using var meter = new Meter(Guid.NewGuid().ToString());
            using var collector = TestTelemetryCollector.Create(o => o.ListenToMeter(meter.Name));
            var counter = meter.CreateCounter<int>("orders");

            await collector.WaitUntilAsync(t =>
            {
                var records = t.Measurements;
                if (records.Count == 0)
                {
                    counter.Add(1);
                }
                return records.Count > 0;
            }, Timeout);
        }

        [Fact]
        public async Task ObservableRequiresExplicitPull()
        {
            using var meter = new Meter(Guid.NewGuid().ToString());
            using var collector = TestTelemetryCollector.Create(o => o.ListenToMeter(meter.Name));
            meter.CreateObservableGauge("depth", () => 42);

            var wait = collector.WaitUntilAsync(t => t.Measurements.Count > 0, Timeout);
            Assert.Empty(collector.Measurements);
            collector.PullObservableInstruments();
            await wait;
            Assert.Single(collector.Measurements);
        }

        [Fact]
        public async Task MissingMatchCanTimeOutOrBeCancelled()
        {
            using var collector = TestTelemetryCollector.Create(_ => { });
            await Assert.ThrowsAsync<TimeoutException>(() =>
                collector.WaitUntilAsync(_ => false, TimeSpan.FromMilliseconds(20)));

            using var cancellation = new CancellationTokenSource();
            var wait = collector.WaitUntilAsync(_ => false, Timeout, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        }

        [Fact]
        public async Task DisposalEndsPendingWait()
        {
            using var collector = TestTelemetryCollector.Create(_ => { });
            var wait = collector.WaitUntilAsync(_ => false, Timeout);
            collector.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => wait);
        }
    }
}
