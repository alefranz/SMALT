using System.Diagnostics;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// AB1 fix: selection is frozen at configuration completion (api-decision.md §1/§3).
    /// Create copies the selected activity-source and meter names after the configuration
    /// lambda runs; mutating the retained options instance afterwards has no effect on
    /// capture. Each test captures the options instance inside the lambda and adds a name
    /// through it after Create returns — the reviewer's live-options probe path — then
    /// asserts the late-added name is not captured while the original selection is
    /// preserved. The empty-initial activity case pins the frozen-empty half (no listener
    /// exists, so the late add cannot bring one into existence); the non-empty activity case
    /// and both meter cases fail on the pre-fix live-options behaviour. Distinct names per
    /// test keep the process-wide listeners isolated under parallel execution; every
    /// scenario is single-threaded and deterministic — the freeze is a configuration-boundary
    /// property, so no concurrency signals are needed.
    /// </summary>
    public class SelectionFreezeTests
    {
        [Fact]
        public void EmptyInitialSelection_LateAddedActivitySourceName_IsNotCaptured()
        {
            const string lateName = "SMALT.Tests.SelectionFreeze.Activity.Empty.Late";

            TestTelemetryOptions? retained = null;
            using var telemetry = TestTelemetryCollector.Create(options =>
            {
                retained = options; // no ListenToActivitySource: the initial selection is empty
            });
            Assert.NotNull(retained);

            // Mutate the retained options AFTER Create returns, the way the reviewer's probe
            // did: the public add method records the name in the caller-mutable set.
            retained!.ListenToActivitySource(lateName);

            // The selection was frozen empty: no activity listener was created, and the late
            // add cannot bring one into existence. A NEW source with the late-added name is
            // unobserved — no listener opts in, so no activity is created and nothing is captured.
            using var source = new ActivitySource(lateName);
            var activity = source.StartActivity("LateAdded");
            Assert.Null(activity);
            Assert.Empty(telemetry.Activities);
        }

        [Fact]
        public void NonEmptyInitialSelection_LateAddedActivitySourceName_IsNotCaptured_OriginalSelectionStillCaptured()
        {
            const string selectedName = "SMALT.Tests.SelectionFreeze.Activity.NonEmpty.Selected";
            const string lateName = "SMALT.Tests.SelectionFreeze.Activity.NonEmpty.Late";

            TestTelemetryOptions? retained = null;
            using var telemetry = TestTelemetryCollector.Create(options =>
            {
                retained = options;
                options.ListenToActivitySource(selectedName);
            });
            Assert.NotNull(retained);

            // A name added through the retained options after Create must not extend capture.
            // Pre-fix, the listener's ShouldListenTo read the live set, so the late name
            // matched a newly constructed source and this assertion failed.
            retained!.ListenToActivitySource(lateName);

            using var lateSource = new ActivitySource(lateName);
            var lateActivity = lateSource.StartActivity("LateAdded");
            Assert.Null(lateActivity); // the frozen ShouldListenTo does not match the late name
            Assert.Empty(telemetry.Activities);

            // The freeze preserves the original selection: a source selected during
            // configuration is still captured.
            using var selectedSource = new ActivitySource(selectedName);
            var activity = selectedSource.StartActivity("OriginallySelected");
            Assert.NotNull(activity);
            activity!.Stop();

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal(selectedName, record.SourceName);
            Assert.Equal("OriginallySelected", record.OperationName);
        }

        [Fact]
        public void EmptyInitialMeterSelection_LateAddedMeterName_IsNotCaptured()
        {
            const string lateName = "SMALT.Tests.SelectionFreeze.Meter.Empty.Late";

            TestTelemetryOptions? retained = null;
            using var telemetry = TestTelemetryCollector.Create(options =>
            {
                retained = options; // no ListenToMeter: the initial meter selection is empty
            });
            Assert.NotNull(retained);

            // The meter listener is created lazily (M2-01): with the frozen empty selection
            // there is no meter listener at all, and the late add cannot bring one into
            // existence. Pre-M2-01 the listener was eager and its InstrumentPublished
            // consulted the live set unconditionally: the late add enabled the new meter's
            // instrument and this assertion failed.
            retained!.ListenToMeter(lateName);

            using var meter = new Meter(lateName);
            var counter = meter.CreateCounter<long>("late.added");
            counter.Add(7);

            Assert.Empty(telemetry.Measurements);
        }

        [Fact]
        public void NonEmptyInitialMeterSelection_LateAddedMeterName_IsNotCaptured_OriginalSelectionStillCaptured()
        {
            const string selectedName = "SMALT.Tests.SelectionFreeze.Meter.NonEmpty.Selected";
            const string lateName = "SMALT.Tests.SelectionFreeze.Meter.NonEmpty.Late";

            TestTelemetryOptions? retained = null;
            using var telemetry = TestTelemetryCollector.Create(options =>
            {
                retained = options;
                options.ListenToMeter(selectedName);
            });
            Assert.NotNull(retained);

            retained!.ListenToMeter(lateName);

            using var lateMeter = new Meter(lateName);
            var lateCounter = lateMeter.CreateCounter<long>("late.added");
            lateCounter.Add(7);
            Assert.Empty(telemetry.Measurements);

            // The freeze preserves the original meter selection.
            using var selectedMeter = new Meter(selectedName);
            var counter = selectedMeter.CreateCounter<long>("originally.selected");
            counter.Add(5);

            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal(selectedName, measurement.MeterName);
            Assert.Equal("originally.selected", measurement.InstrumentName);
            Assert.Equal(5L, measurement.Value);
        }
    }
}
