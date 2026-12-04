using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using SMALT;
using Xunit;

namespace SMALT.PackedConsumer
{
    /// <summary>
    /// Portable contract checks for the packed package. Every
    /// assertion holds on BOTH runtimes: nested correlation is checked through
    /// the typed <see cref="ActivityRecord.TraceId"/>/<see cref="ActivityRecord.SpanId"/>
    /// relations (never the flag-byte strings), the native <c>Id</c>/<c>ParentId</c>
    /// captures are compared against the runtime's own strings (verbatim,
    /// unrepaired), the <see cref="ActivityTraceFlags.Recorded"/> bit is checked
    /// in isolation (never the full flag byte), and the sequential
    /// dispose-then-construct case asserts the outcome sealed on both runtimes.
    /// The nine version-pinned core tests (<c>RuntimeScope=VersionPinned</c>,
    /// docs/design/api-decision.md §5) are deliberately NOT asserted here.
    /// Source and meter names are distinct per test and every capture is
    /// disposed, so the suite is parallel-safe.
    /// </summary>
    public class ConsumerContractTests
    {
        [Fact]
        public void NestedActivities_CorrelateThroughTypedTraceAndSpanRelations()
        {
            // Arrange: select the source by its exact name (single Create path).
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.PackedConsumer.NestedCorrelation"));

            using var source = new ActivitySource("SMALT.PackedConsumer.NestedCorrelation");

            // Act: an ambient parent and child, through the same source.
            using (var parent = source.StartActivity("parent")!)
            {
                using var child = source.StartActivity("child")!;
                child.SetTag("step", 1);
                child.Stop();
                parent.Stop();
            }

            // Assert: ordinary xUnit assertions on the typed relations.
            var records = telemetry.Activities.ToArray();
            var parentRecord = Assert.Single(records, r => r.OperationName == "parent");
            var childRecord = Assert.Single(records, r => r.OperationName == "child");
            Assert.Equal(parentRecord.TraceId, childRecord.TraceId);
            Assert.Equal(parentRecord.SpanId, childRecord.ParentSpanId);
            Assert.Equal(1, childRecord.Tags["step"]);
        }

        [Fact]
        public void NativeIdAndParentId_AreCapturedVerbatimFromTheRuntime()
        {
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.PackedConsumer.VerbatimIds"));

            using var source = new ActivitySource("SMALT.PackedConsumer.VerbatimIds");

            using (var parent = source.StartActivity("parent")!)
            {
                using var child = source.StartActivity("child")!;
                var parentNativeId = parent.Id;
                var childNativeId = child.Id;
                child.Stop();
                parent.Stop();

                // Assert: the records hold the runtime-supplied strings, unrepaired.
                var records = telemetry.Activities.ToArray();
                var parentRecord = Assert.Single(records, r => r.OperationName == "parent");
                var childRecord = Assert.Single(records, r => r.OperationName == "child");
                Assert.Null(parentRecord.ParentId);
                Assert.Equal(default, parentRecord.ParentSpanId);
                Assert.Equal(parentNativeId, childRecord.ParentId);
                Assert.Equal(childNativeId, childRecord.Id);
            }
        }

        [Fact]
        public void CollectorNeverSetsTheRecordedBit_IndependentOfTheOtherTraceFlags()
        {
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.PackedConsumer.RecordedBit"));

            using var source = new ActivitySource("SMALT.PackedConsumer.RecordedBit");

            using var activity = source.StartActivity("op")!;
            activity.Stop();

            // The collector samples AllData without setting Recorded. Only the
            // Recorded bit is asserted — the full flag byte is a
            // version-pinned observation (api-decision.md §4) and is not
            // portable across runtimes.
            Assert.Equal(ActivityTraceFlags.None, activity.ActivityTraceFlags & ActivityTraceFlags.Recorded);

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("op", record.OperationName);
        }

        [Fact]
        public void Measurements_ArriveAsRawValuesWithTheirIdentityAndTags()
        {
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.PackedConsumer.RawMetrics"));

            using var meter = new Meter("SMALT.PackedConsumer.RawMetrics");

            var counter = meter.CreateCounter<long>("raw.counter");
            counter.Add(7, new KeyValuePair<string, object?>("unit", "pcs"));
            var histogram = meter.CreateHistogram<double>("raw.histogram");
            histogram.Record(1.5);
            histogram.Record(2.5);

            // Assert: the emitted measurements themselves, not SDK aggregates.
            var measurements = telemetry.Measurements.ToArray();
            Assert.Equal(3, measurements.Length);

            var counterRecord = Assert.Single(measurements, m => m.InstrumentName == "raw.counter");
            Assert.Equal("SMALT.PackedConsumer.RawMetrics", counterRecord.MeterName);
            Assert.IsType<long>(counterRecord.Value);
            Assert.Equal(7L, counterRecord.Value);
            Assert.Equal("pcs", counterRecord.Tags["unit"]);

            var histogramRecords = measurements
                .Where(m => m.InstrumentName == "raw.histogram")
                .OrderBy(m => (double)m.Value)
                .ToArray();
            Assert.Equal(2, histogramRecords.Length);
            Assert.Equal(1.5, histogramRecords[0].Value);
            Assert.Equal(2.5, histogramRecords[1].Value);
        }

        [Fact]
        public void PullObservableInstruments_DeliversFreshValuesAndReadsNeverPull()
        {
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.PackedConsumer.ObservablePull"));

            using var meter = new Meter("SMALT.PackedConsumer.ObservablePull");
            var value = 0;
            var gauge = meter.CreateObservableGauge<int>("pull.gauge", () => ++value);

            // A read is an inspection: it never invokes the MeasureFunc.
            Assert.Empty(telemetry.Measurements);

            telemetry.PullObservableInstruments();
            var first = Assert.Single(telemetry.Measurements);
            Assert.Equal(1, first.Value);

            // A second pull delivers the CURRENT value as one fresh raw
            // measurement — no accumulation, no delta, no deduplication.
            telemetry.PullObservableInstruments();
            var afterSecondPull = telemetry.Measurements.ToArray();
            Assert.Equal(2, afterSecondPull.Length);
            Assert.Equal(2, afterSecondPull[1].Value);
        }

        [Fact]
        public void Clear_ResetsTheEpochAndKeepsTheListenersActive()
        {
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.PackedConsumer.ClearEpoch"));

            using var source = new ActivitySource("SMALT.PackedConsumer.ClearEpoch");

            using (var first = source.StartActivity("first")!)
            {
                first.Stop();
            }
            var before = telemetry.Activities.ToArray();
            var firstRecord = Assert.Single(before);
            Assert.Equal("first", firstRecord.OperationName);

            // Act: drop the setup captures between phases of one scenario.
            telemetry.Clear();
            Assert.Empty(telemetry.Activities);

            using (var second = source.StartActivity("second")!)
            {
                second.Stop();
            }

            // Assert: only post-reset records survive, and the earlier read
            // is a stable snapshot, unchanged by the reset.
            var after = telemetry.Activities.ToArray();
            var record = Assert.Single(after);
            Assert.Equal("second", record.OperationName);
            // The earlier read is a stable snapshot, unchanged by the reset.
            Assert.Single(before);
        }

        [Fact]
        public void Disposal_KeepsTheCapturedRecordsReadable()
        {
            var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.PackedConsumer.DisposalReadable"));

            using var source = new ActivitySource("SMALT.PackedConsumer.DisposalReadable");

            using (var activity = source.StartActivity("kept")!)
            {
                activity.Stop();
            }

            telemetry.Dispose();

            // Disposal invalidates nothing already captured.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("kept", record.OperationName);
        }

        [Fact]
        public void SourceConstructedAfterDisposal_CapturesNothing_OnEitherRuntime()
        {
            var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.PackedConsumer.DisposalThenConstruct"));

            // Act: the collector is disposed first; the source is constructed
            // sequentially, only after disposal has completed.
            telemetry.Dispose();

            using var source = new ActivitySource("SMALT.PackedConsumer.DisposalThenConstruct");
            using var activity = source.StartActivity("late");

            // Assert: the listener is gone, so there is nothing to capture on
            // either runtime (SMALT also stops sampling and capturing new
            // activities under the mid-construction race window on both
            // runtimes; only the raw runtime HasListeners() observation differs).
            Assert.Null(activity);
            Assert.Empty(telemetry.Activities);
        }

        [Fact]
        public void OneCreatePath_CapturesBothSignalsFromOneCollector()
        {
            // Arrange: one Create selects both the activity source and the meter.
            using var telemetry = TestTelemetryCollector.Create(options =>
            {
                options.ListenToActivitySource("SMALT.PackedConsumer.BothSignals");
                options.ListenToMeter("SMALT.PackedConsumer.BothSignals");
            });

            using var source = new ActivitySource("SMALT.PackedConsumer.BothSignals");
            using (var activity = source.StartActivity("op")!)
            {
                activity.SetTag("step", 1);
                activity.Stop();
            }

            using var meter = new Meter("SMALT.PackedConsumer.BothSignals");
            meter.CreateCounter<long>("op.count").Add(3);

            // Assert: both signals read from the one collector.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("op", record.OperationName);

            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("op.count", measurement.InstrumentName);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(3L, measurement.Value);
        }
    }

    /// <summary>
    /// Runtime proof for the dual-runtime consumer run: the test
    /// assembly's target framework and the running runtime must agree, so a
    /// net10.0 run cannot silently roll forward onto .NET 11 (or vice versa).
    /// </summary>
    public class RuntimeProofTests
    {
        [Fact]
        public void TheRunningRuntime_MatchesTheTargetFramework()
        {
            var tfm = typeof(RuntimeProofTests).Assembly
                .GetCustomAttribute<TargetFrameworkAttribute>()!;

            // The moniker is ".NETCoreApp,Version=v10.0" / "v11.0" — the
            // target framework's major must match the running runtime's.
            var moniker = tfm.FrameworkName!;
            var version = Version.Parse(moniker[(moniker.IndexOf("Version=", StringComparison.Ordinal) + "Version=".Length)..].TrimStart('v'));

            Assert.Equal(version.Major, Environment.Version.Major);
        }
    }
}
