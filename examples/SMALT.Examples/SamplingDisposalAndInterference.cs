using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples.Lifecycle
{
    public class SamplingDisposalAndInterference
    {
        [Fact]
        public void TheCollectorRequestsFullData_WithoutSettingTheRecordedBit()
        {
            const string sourceName = "SMALT.Examples.Lifecycle.Sampling";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            using var activity = source.StartActivity("Probe");
            activity?.SetTag("probe", "on");
            activity?.Stop();

            var record = Assert.Single(telemetry.Activities);

            // Full data was requested: the tag is captured with the record.
            Assert.Equal("on", record.Tags["probe"]);

            // The collector samples with AllData, which requests full data without
            // setting the Recorded bit, so a root activity carries no Recorded bit
            // from this collector. The default id format is W3C, so the captured
            // native id is "00-{trace}-{span}-{flags}"; check only the Recorded bit
            // (0x01) of the flags byte — never the full byte (docs/design/api-decision.md
            // §3–§4).
            var flags = Convert.ToByte(record.Id[^2..], 16);
            Assert.Equal(0x00, flags & 0x01);
        }

        [Fact]
        public void CapturedRecordsRemainReadableAfterDisposal_AndNoNewCaptureHappens()
        {
            const string sourceName = "SMALT.Examples.Lifecycle.Disposal";

            var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            var before = source.StartActivity("BeforeDisposal");
            Assert.NotNull(before);
            before!.Stop();

            telemetry.Dispose();

            // Records already captured remain readable; disposal does not clear them.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("BeforeDisposal", record.OperationName);

            // Capture has stopped: the listener is gone from the source, so a new
            // start is unobserved and returns null.
            var after = source.StartActivity("AfterDisposal");
            Assert.Null(after);
            Assert.Single(telemetry.Activities);
        }

        [Fact]
        public void ClearDiscardsCapturesWhileDisposalKeepsThem()
        {
            const string sourceName = "SMALT.Examples.Lifecycle.Clear";

            var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var source = new ActivitySource(sourceName);

            source.StartActivity("Setup")?.Stop();
            Assert.Single(telemetry.Activities);

            // Clear discards the captured records, and the listeners stay active:
            // the same source keeps capturing.
            telemetry.Clear();
            Assert.Empty(telemetry.Activities);

            source.StartActivity("PhaseTwo")?.Stop();
            var phaseTwo = Assert.Single(telemetry.Activities);
            Assert.Equal("PhaseTwo", phaseTwo.OperationName);

            telemetry.Dispose();
            // Disposal, by contrast, keeps what was captured.
            Assert.Equal("PhaseTwo", Assert.Single(telemetry.Activities).OperationName);
        }

        [Fact]
        public void CollectorsWithDistinctNamesDoNotInterfere()
        {
            const string nameA = "SMALT.Examples.Lifecycle.Alpha";
            const string nameB = "SMALT.Examples.Lifecycle.Beta";

            using var telemetryA = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(nameA));
            using var telemetryB = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(nameB));
            using var sourceA = new ActivitySource(nameA);
            using var sourceB = new ActivitySource(nameB);

            sourceA.StartActivity("AlphaWork")?.Stop();
            sourceB.StartActivity("BetaWork")?.Stop();

            Assert.Equal("AlphaWork", Assert.Single(telemetryA.Activities).OperationName);
            Assert.Equal("BetaWork", Assert.Single(telemetryB.Activities).OperationName);
        }
    }
}
