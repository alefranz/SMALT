using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Reflection;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M2-01: meter selection and listener lifetime for the combined collector.
    /// Each test is a self-contained consumer scenario using a distinct meter name, because
    /// the meter and listener registries are process-wide (the static <c>s_allMeters</c> and
    /// <c>s_allStartedListeners</c>) and other tests in this assembly register listeners and
    /// create meters in parallel. The decisions these tests exercise are recorded in
    /// docs/design/api-decision.md (§1 lazy meter listener, §3 no per-instrument filter and
    /// the publication-dispatch boundary). Instrument publication and
    /// the measurement callbacks are synchronous on the creating/emitting thread, so these
    /// single-threaded scenarios are deterministic without timing.
    /// </summary>
    public class MeterSelectionTests
    {
        // ---- Discovery matrix (spike probes 1–3): instruments before and after the collector ----

        [Fact]
        public void InstrumentsCreatedBeforeAndAfterCollector_AreBothCaptured()
        {
            const string name = "SMALT.Tests.MeterSelection.Discovery";

            using var meter = new Meter(name);
            // Created BEFORE the collector: discovered at the collector's Start replay
            // (probe 2 — a late-started listener discovers pre-existing instruments at Start).
            var earlyCounter = meter.CreateCounter<long>("early.counter");

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));

            // Created AFTER the collector's listener started: discovered at instrument
            // creation (probe 1 — a started listener is published to at the factory call).
            var lateCounter = meter.CreateCounter<long>("late.counter");

            earlyCounter.Add(1);
            lateCounter.Add(2);

            var measurements = telemetry.Measurements;
            Assert.Equal(2, measurements.Count);
            Assert.Equal(name, measurements[0].MeterName);
            Assert.Equal("early.counter", measurements[0].InstrumentName);
            Assert.Equal(1L, measurements[0].Value);
            Assert.Equal(name, measurements[1].MeterName);
            Assert.Equal("late.counter", measurements[1].InstrumentName);
            Assert.Equal(2L, measurements[1].Value);
        }

        // ---- §3 / probe 6: no runtime name selection — matching is the collector's gate ----

        [Fact]
        public void UnrelatedMeter_IsExcluded_WhenInstrumentNameIsShared()
        {
            // Probe 6: instruments sharing the same instrument name across meters are
            // selected independently — the runtime performs no name-based selection on the
            // publication or record path, and the gate is the collector's own
            // InstrumentPublished match on the frozen meter name. Emissions from the
            // unselected meter are unobserved regardless of the shared instrument name.
            const string selectedName = "SMALT.Tests.MeterSelection.Unrelated.Selected";
            const string unselectedName = "SMALT.Tests.MeterSelection.Unrelated.Other";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(selectedName));

            using var selectedMeter = new Meter(selectedName);
            using var unselectedMeter = new Meter(unselectedName);
            var selectedCounter = selectedMeter.CreateCounter<long>("requests");
            var unselectedCounter = unselectedMeter.CreateCounter<double>("requests"); // same instrument name

            selectedCounter.Add(1);
            unselectedCounter.Add(3.5);
            selectedCounter.Add(2);

            var measurements = telemetry.Measurements;
            Assert.Equal(2, measurements.Count);
            Assert.Equal(selectedName, measurements[0].MeterName);
            Assert.Equal("requests", measurements[0].InstrumentName);
            Assert.Equal(1L, measurements[0].Value);
            Assert.Equal(selectedName, measurements[1].MeterName);
            Assert.Equal("requests", measurements[1].InstrumentName);
            Assert.Equal(2L, measurements[1].Value);
        }

        // ---- §1: lazy meter-listener creation ---------------------------------------------

        [Fact]
        public void NoMetersSelected_CapturesNoMeasurements()
        {
            // Consumer-visible half of the lazy gate: an activity-only collector selects no
            // meter, so no meter listener exists and no instrument of the (unselected) meter
            // is ever enabled — its emissions are unobserved.
            const string sourceName = "SMALT.Tests.MeterSelection.Lazy.Source";
            const string meterName = "SMALT.Tests.MeterSelection.Lazy.Meter";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));

            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("unobserved.counter");
            counter.Add(5);

            Assert.Empty(telemetry.Measurements);
        }

        [Fact]
        public void MeterListener_IsCreatedOnlyWhenAtLeastOneMeterSelected()
        {
            // White-box check (the mirror of the activity-side test): lazy creation has no
            // consumer-visible signature beyond non-capture (a never-matching eager listener
            // would also capture nothing), so the "created only if >= 1 meter is selected"
            // guarantee is asserted on the listener field directly. This gate is also what
            // keeps an activity-only collector from forcing the static "System.Runtime"
            // meter into existence through the MeterListener constructor.
            using var sourceOnly = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Tests.MeterSelection.LazyField.Source"));
            Assert.Null(GetMeterListener(sourceOnly));

            using var empty = TestTelemetryCollector.Create(_ => { });
            Assert.Null(GetMeterListener(empty));

            using var withMeter = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Tests.MeterSelection.LazyField.Meter"));
            Assert.NotNull(GetMeterListener(withMeter));
        }

        private static MeterListener? GetMeterListener(TestTelemetryCollector collector)
        {
            var field = typeof(TestTelemetryCollector)
                .GetField("_meterListener", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            return (MeterListener?)field!.GetValue(collector);
        }

        // ---- §3: the publication-dispatch boundary ----------------------------------------

        [Fact]
        public void EarlierListenerThrowDuringPublication_LeavesInstrumentRegisteredButUncaptured_AndPropagatesToCreatingThread()
        {
            // The publication-dispatch boundary (api-decision.md §3, spike .NET 10 API notes):
            // the instrument constructor publishes synchronously on the creating thread,
            // walking a snapshot of the STARTED listeners in start order with no exception
            // handling (Instrument.cs:84-110, the invoke at 107). A throw from an
            // earlier-started listener's InstrumentPublished aborts the dispatch before the
            // collector's callback runs — the instrument is registered with its meter
            // (Meter.AddInstrument runs before the dispatch, Instrument.cs:95) but never
            // enabled for the collector, so it is uncaptured, and the throw propagates out of
            // the instrument factory call to the instrument-creating thread (this thread).
            const string name = "SMALT.Tests.MeterSelection.PublicationBoundary";
            const string abortMessage = "earlier listener aborts the publication dispatch";

            // Earlier-started raw listener. It throws for this test's meter name ONLY, so the
            // instrument creation of other parallel tests is never aborted (distinct-name
            // convention; the registries are process-wide).
            var earlier = new MeterListener
            {
                InstrumentPublished = (instrument, _) =>
                {
                    if (instrument.Meter.Name == name)
                    {
                        throw new InvalidOperationException(abortMessage);
                    }
                }
            };

            // Recorder listener: a late Start replays the process-wide instrument snapshot
            // (Meter.GetPublishedInstruments walks each meter's instrument list,
            // Meter.cs:601-619), so it observes whether the instrument survived the aborted
            // dispatch as a registration.
            var published = new List<string>();
            var publishedGate = new object();

            MeterListener? recorder = null;
            TestTelemetryCollector? telemetry = null;
            Meter? meter = null;
            Counter<long>? orphanInstrument = null;
            try
            {
                earlier.Start(); // started BEFORE the collector's listener — start order is dispatch order

                telemetry = TestTelemetryCollector.Create(options => options.ListenToMeter(name));
                meter = new Meter(name); // meter construction publishes nothing (Meter.cs:75-100)

                // The throw propagates to the instrument-creating thread: the dispatch
                // snapshot contains the earlier listener before the collector's, and the
                // earlier listener throws before the collector's callback can enable.
                var ex = Assert.Throws<InvalidOperationException>(() => meter!.CreateCounter<long>("orphan"));
                Assert.Equal(abortMessage, ex.Message);

                // The aborted dispatch left the instrument registered with the meter — the
                // orphan is in the meter's instrument list, discoverable by a LATER-started
                // listener's Start replay (the collector's own listener already started, so
                // it can no longer observe the registration).
                earlier.Dispose();
                recorder = new MeterListener
                {
                    InstrumentPublished = (instrument, _) =>
                    {
                        if (instrument.Meter.Name == name)
                        {
                            lock (publishedGate)
                            {
                                published.Add(instrument.Name);
                                orphanInstrument ??= (Counter<long>)instrument; // retain the replayed instrument for emission (it was created by CreateCounter<long>)
                            }
                        }
                    }
                };
                recorder.Start(); // the replay runs synchronously during Start (probe 2)

                Assert.Contains("orphan", PublishedFor(published, publishedGate));

                // The orphan was never enabled for the collector (its InstrumentPublished
                // never ran for it), so it is uncaptured — asserted ON the orphan itself: the
                // recorder below retains the replayed instrument and the test emits from it,
                // so the miss is proven as the enabling boundary, not as a side-effect of the
                // factory call having thrown (the instance was unreachable before the replay;
                // it is now reachable and live). A control whose PUBLICATION dispatch and
                // MEASUREMENT record walk both reach the collector's callback enables and
                // captures normally (two separate walks — enablement alone does not guarantee
                // a record): the control below proves the collector's path is intact,
                // isolating the miss to the aborted dispatch.
                Assert.NotNull(orphanInstrument);
                orphanInstrument!.Add(7L);

                var control = meter.CreateCounter<long>("controlled");
                control.Add(5);

                var measurements = telemetry!.Measurements;
                Assert.Single(measurements);
                Assert.Equal("controlled", measurements[0].InstrumentName);
                Assert.Equal(5L, measurements[0].Value);
                Assert.DoesNotContain(measurements, m => m.InstrumentName == "orphan");
            }
            finally
            {
                earlier.Dispose();
                recorder?.Dispose();
                telemetry?.Dispose();
                meter?.Dispose();
            }
        }

        private static string[] PublishedFor(List<string> published, object publishedGate)
        {
            lock (publishedGate)
            {
                return published.ToArray();
            }
        }
    }
}
