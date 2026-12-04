using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M2-02: the explicit observable pull on the combined collector —
    /// <c>PullObservableInstruments</c>. Each test is a self-contained consumer scenario using a
    /// distinct meter name, because the meter and listener registries are process-wide (the
    /// static <c>s_allMeters</c> and <c>s_allStartedListeners</c>) and other tests in this
    /// assembly register listeners and create meters in parallel. The pull is synchronous on
    /// the pulling thread — the collection walk invokes the MeasureFuncs and dispatches the
    /// measurement callbacks before it returns, so the single-threaded scenarios are
    /// deterministic without timing. See docs/design/api-decision.md §6.
    /// </summary>
    public class ObservablePullTests
    {
        // ---- Probe 11: successive pulls across the three observable kinds -------------------

        [Fact]
        public void SuccessivePulls_EachDeliversCurrentValueAsOneFreshMeasurement_NoAccumulationDeltaOrDedup()
        {
            // Probe 11, across observable gauges, counters and up-down counters: nothing is
            // delivered before an explicit pull, and each pull re-invokes each MeasureFunc and
            // delivers the CURRENT value as one fresh raw measurement — no accumulation
            // (a pull 2 of 30 would be), no delta (a pull 2 of 10 would be), no deduplication
            // (a pull 3 with an unchanged value would deliver nothing). A value-only Func<T>
            // delivers an empty tag span. The values are driven by test-owned state, so a
            // pull can also be made with an unchanged value.
            const string name = "SMALT.Tests.ObservablePull.Successive";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);

            var gaugeValue = 10.0;
            var counterValue = 10L;
            var upDownValue = 10;
            var gaugeCalls = 0;
            var counterCalls = 0;
            var upDownCalls = 0;

            // Created in this order: the collector's listener enables instruments in
            // first-enable (creation) order and the pull walks that order (the enabled list
            // tail-appends — MeterListener.cs:78, DiagLinkedList.cs:74-94).
            // Typed delegate variables: the MeasureFuncs are named through explicitly typed
            // Func<T> delegates to make the value-only overload explicit.
            Func<double> observeGauge = () =>
            {
                gaugeCalls++;
                return gaugeValue;
            };
            Func<long> observeCounter = () =>
            {
                counterCalls++;
                return counterValue;
            };
            Func<int> observeUpDown = () =>
            {
                upDownCalls++;
                return upDownValue;
            };

            var gauge = meter.CreateObservableGauge<double>("temperature.celsius", observeGauge,
                unit: "C", description: "Current temperature.");
            var counter = meter.CreateObservableCounter<long>("requests.active", observeCounter,
                unit: "requests", description: "Active requests.");
            var upDown = meter.CreateObservableUpDownCounter<int>("queue.depth", observeUpDown,
                unit: "items", description: "Current queue depth.");

            // Nothing is delivered before an explicit collection (probe 11 — no path collects
            // an observable instrument before the first explicit call), and the reads that
            // establish it invoke no MeasureFunc: inspection is not an act.
            Assert.Empty(telemetry.Measurements);
            Assert.Empty(telemetry.Measurements);
            Assert.Empty(telemetry.Activities);
            Assert.Equal(0, gaugeCalls);
            Assert.Equal(0, counterCalls);
            Assert.Equal(0, upDownCalls);

            // Pull 1: one fresh measurement per instrument, each the current value, with the
            // instrument's identity and an empty tag span (the value-only Func<T> path builds
            // the no-tag Measurement — the shared empty tag array, probe 11).
            telemetry.PullObservableInstruments();

            var first = telemetry.Measurements;
            Assert.Equal(3, first.Count);
            Assert.Equal(1, gaugeCalls);
            Assert.Equal(1, counterCalls);
            Assert.Equal(1, upDownCalls);

            Assert.Equal(name, first[0].MeterName);
            Assert.Equal("temperature.celsius", first[0].InstrumentName);
            Assert.Equal("C", first[0].Unit);
            Assert.Equal("Current temperature.", first[0].Description);
            Assert.IsType<double>(first[0].Value);
            Assert.Equal(10.0, first[0].Value);
            Assert.Empty(first[0].Tags);

            Assert.Equal("requests.active", first[1].InstrumentName);
            Assert.Equal("requests", first[1].Unit);
            Assert.Equal("Active requests.", first[1].Description);
            Assert.IsType<long>(first[1].Value);
            Assert.Equal(10L, first[1].Value);
            Assert.Empty(first[1].Tags);

            Assert.Equal("queue.depth", first[2].InstrumentName);
            Assert.Equal("items", first[2].Unit);
            Assert.Equal("Current queue depth.", first[2].Description);
            Assert.IsType<int>(first[2].Value);
            Assert.Equal(10, first[2].Value);
            Assert.Empty(first[2].Tags);

            // Pull 2: the values change; each instrument delivers the CURRENT value as one
            // fresh measurement — not an accumulation of both pulls (which would be 30) and
            // not a delta (which would be 10).
            gaugeValue = 20.0;
            counterValue = 20L;
            upDownValue = 20;

            telemetry.PullObservableInstruments();

            var second = telemetry.Measurements;
            Assert.Equal(6, second.Count);
            Assert.Equal(20.0, second[3].Value);
            Assert.Equal(20L, second[4].Value);
            Assert.Equal(20, second[5].Value);

            // Pull 3: the values are unchanged; each instrument still delivers one fresh
            // measurement of the same value — no deduplication across pulls (the observable
            // classes hold no prior-value state — ObservableCounter.cs:18,
            // ObservableInstrument.cs:15-41 — so there is nothing to deduplicate against).
            telemetry.PullObservableInstruments();

            var third = telemetry.Measurements;
            Assert.Equal(9, third.Count);
            Assert.Equal(20.0, third[6].Value);
            Assert.Equal(20L, third[7].Value);
            Assert.Equal(20, third[8].Value);
            Assert.Equal(3, gaugeCalls);
            Assert.Equal(3, counterCalls);
            Assert.Equal(3, upDownCalls);
        }

        // ---- §6: reads do not pull -----------------------------------------------------------

        [Fact]
        public void Reads_NeverInvokeMeasureFuncs_InspectionIsNotAnAct()
        {
            // The settled §6 expectation: a read that invoked the SUT's MeasureFuncs would turn
            // an inspection into an act. Reading Measurements (and Activities) before and
            // after pulls must never invoke a MeasureFunc; only the pull does.
            const string name = "SMALT.Tests.ObservablePull.ReadsNoPull";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);

            var calls = 0;
            var value = 1.0;
            meter.CreateObservableGauge<double>("read.no.pull", () =>
            {
                calls++;
                return value;
            });

            Assert.Empty(telemetry.Measurements);
            Assert.Empty(telemetry.Activities);
            Assert.Empty(telemetry.Measurements);
            Assert.Equal(0, calls);

            telemetry.PullObservableInstruments();
            Assert.Equal(1, calls);
            Assert.Single(telemetry.Measurements);

            // A read after the pull returns the recorded measurement without re-invoking.
            var snapshot = telemetry.Measurements;
            Assert.Single(snapshot);
            Assert.Equal(1.0, snapshot[0].Value);
            Assert.Equal(1, calls);

            // And the next pull — not the read — is what re-invokes.
            value = 2.0;
            telemetry.PullObservableInstruments();
            Assert.Equal(2, calls);
            Assert.Equal(2, telemetry.Measurements.Count);
            Assert.Equal(2.0, telemetry.Measurements[1].Value);
        }

        // ---- §6: pull with no meter selected --------------------------------------------------

        [Fact]
        public void PullWithNoMeterSelected_IsNoOp_AndMeasureFuncNotInvoked()
        {
            // The M2-01 lazy gate leaves no meter listener when no meter is selected, so the
            // pull is a no-op: no throw, no measurement, and the (unselected) meter's
            // MeasureFunc is never invoked. Both the empty-selection and the activity-only
            // shapes of the gate are exercised.
            const string sourceName = "SMALT.Tests.ObservablePull.NoMeterSelected.Source";
            const string meterName = "SMALT.Tests.ObservablePull.NoMeterSelected.Meter";

            using var empty = TestTelemetryCollector.Create(_ => { });
            using var activityOnly = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName));
            using var meter = new Meter(meterName);

            var calls = 0;
            // Typed delegate: the value-only Func<long> overload is the one exercised here,
            // named through an explicitly typed delegate to make that choice explicit.
            Func<long> observeNeverPulled = () =>
            {
                calls++;
                return 5;
            };
            meter.CreateObservableCounter<long>("never.pulled", observeNeverPulled);

            empty.PullObservableInstruments();
            activityOnly.PullObservableInstruments();

            Assert.Empty(empty.Measurements);
            Assert.Empty(activityOnly.Measurements);
            Assert.Equal(0, calls);
        }

        // ---- §6: pull after disposal ------------------------------------------------------------

        [Fact]
        public void PullAfterDisposal_IsNoOp_AndCapturedMeasurementsRemainReadable()
        {
            // The post-disposal pull is a no-op, no throw (the §6 decision): the runtime's
            // RecordObservableInstruments has no disposed guard and walks the enabled list
            // Dispose has already cleared (MeterListener.cs:211-241), and the collector has
            // nulled the listener — so a pull after Dispose delivers nothing and re-invokes
            // no MeasureFunc. Consistent with the §5 observed-snapshot philosophy, the
            // measurement captured before disposal remains readable afterwards.
            const string name = "SMALT.Tests.ObservablePull.AfterDisposal";

            using var meter = new Meter(name);
            var calls = 0;
            var value = 1.5;
            meter.CreateObservableGauge<double>("after.disposal", () =>
            {
                calls++;
                return value;
            });

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));

            telemetry.PullObservableInstruments();
            Assert.Single(telemetry.Measurements);
            Assert.Equal(1, calls);

            telemetry.Dispose();

            // The post-disposal pull must be a no-op: Record.Exception captures any throw and
            // Assert.Null fails with it shown (xunit v2 has no NoThrow).
            Assert.Null(Record.Exception(() => telemetry.PullObservableInstruments()));
            Assert.Single(telemetry.Measurements);
            Assert.Equal(1.5, telemetry.Measurements[0].Value);
            Assert.Equal(1, calls);

            // Repeated pulls after disposal are no-ops as well.
            telemetry.PullObservableInstruments();
            Assert.Single(telemetry.Measurements);
            Assert.Equal(1, calls);
        }

        // ---- Probe 12: a throwing MeasureFunc ---------------------------------------------------

        [Fact]
        public void ThrowingMeasureFunc_WalkContinues_AndPullThrowsAggregateWithOriginalInners()
        {
            // Probe 12: a per-instrument throw does not abort the walk — the walk advances to
            // the next instrument (MeterListener.cs:224-235) — and the pull then throws a
            // single AggregateException whose inners are the ORIGINAL exceptions (asserted by
            // instance identity, no Flatten). The throwing instrument is created first, so it
            // is enabled and visited first: the good instrument's measurement is delivered
            // before the aggregate surfaces.
            const string name = "SMALT.Tests.ObservablePull.ThrowingFunc";
            const string abortMessage = "observable callback aborts";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);

            var thrown = new InvalidOperationException(abortMessage);
            var throwingCalls = 0;
            var goodCalls = 0;
            // Typed delegate variables: the MeasureFuncs are named through explicitly typed
            // Func<T> delegates to make the value-only overload explicit.
            Func<long> observeThrowing = () =>
            {
                throwingCalls++;
                throw thrown;
            };
            Func<long> observeGood = () =>
            {
                goodCalls++;
                return 7;
            };
            meter.CreateObservableCounter<long>("throwing.counter", observeThrowing);
            meter.CreateObservableCounter<long>("good.counter", observeGood);

            var aggregate = Assert.Throws<AggregateException>(() => telemetry.PullObservableInstruments());
            Assert.Same(thrown, Assert.Single(aggregate.InnerExceptions));

            // The walk continued past the throwing instrument: the good counter's measurement
            // was already recorded when the aggregate surfaced, and the throwing one produced
            // none (its callback threw before it could return a value to wrap).
            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal(name, measurement.MeterName);
            Assert.Equal("good.counter", measurement.InstrumentName);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(7L, measurement.Value);
            Assert.Equal(1, throwingCalls);
            Assert.Equal(1, goodCalls);

            // One throw does not poison the tick: a further pull re-invokes both instruments
            // and delivers the good counter's measurement again, throwing the same original
            // instance again.
            var again = Assert.Throws<AggregateException>(() => telemetry.PullObservableInstruments());
            Assert.Same(thrown, Assert.Single(again.InnerExceptions));
            Assert.Equal(2, telemetry.Measurements.Count);
            Assert.Equal("good.counter", telemetry.Measurements[1].InstrumentName);
            Assert.Equal(7L, telemetry.Measurements[1].Value);
            Assert.Equal(2, throwingCalls);
            Assert.Equal(2, goodCalls);
        }

        // ---- Probe 13: the enabling gate on the collection path --------------------------------

        [Fact]
        public void UnselectedMeterObservable_IsNotPulled_MeasureFuncNotInvoked()
        {
            // Probe 13: the collection walk visits only the listener's enabled instruments,
            // and the collector enables only the instruments of the selected (frozen) meters
            // (§3). An observable instrument of an unselected meter — sharing the same
            // instrument name, so no name-based explanation fits — is in no collection walk:
            // its MeasureFunc is never invoked and nothing is delivered for it.
            const string selectedName = "SMALT.Tests.ObservablePull.Unselected.Selected";
            const string unselectedName = "SMALT.Tests.ObservablePull.Unselected.Other";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(selectedName));
            using var selectedMeter = new Meter(selectedName);
            using var unselectedMeter = new Meter(unselectedName);

            var selectedCalls = 0;
            var unselectedCalls = 0;
            selectedMeter.CreateObservableGauge<double>("shared.name", () =>
            {
                selectedCalls++;
                return 5.0;
            });
            unselectedMeter.CreateObservableGauge<double>("shared.name", () =>
            {
                unselectedCalls++;
                return 9.0;
            });

            telemetry.PullObservableInstruments();

            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal(selectedName, measurement.MeterName);
            Assert.Equal("shared.name", measurement.InstrumentName);
            Assert.Equal(5.0, measurement.Value);
            Assert.Equal(1, selectedCalls);
            Assert.Equal(0, unselectedCalls);
        }

        // ---- M3-01: a tagged, multi-value observable pins the per-(pull, pair) delivery and
        // the §4 snapshot contract on the pulled record --------------------------------------

        [Fact]
        public void MultiValueTaggedObservable_PullDeliversPerValueRecords_AndSharedSnapshotSemanticsHold()
        {
            // The tagged enumerable MeasureFunc overload arrives through the same M2-01
            // recording path as the value-only path (api-decision.md §6): the MeasureFunc
            // returns TWO distinct tagged measurements per pull — different tag sets per pair,
            // with the values and the "scope" tag varying per pull so the pulls are
            // distinguishable — and each pulled value arrives as one fresh raw measurement:
            // one MeasurementRecord per (pull, pair), asserted below as the EXACT records
            // (count, value, unit, instrument identity, per-record tags), so a regression
            // that drops the second element of the returned enumerable fails the per-(pull)
            // count.
            //
            // The §4 snapshot decisions are pinned on the pulled record as the settled
            // CONTRACT: each record's tag entries are fixed at emission (rewriting the
            // caller's source tag array afterwards does not rewrite the captured record, and
            // pull 2's distinct entries leave pull 1's records unchanged), the tag VALUES
            // remain shared references (§4 decision b — mutating the shared value object is
            // visible through the already-captured record), and the captured tag dictionary is
            // the non-castable read-only snapshot surface (§4 decision c — no mutable
            // dictionary interface, generic or non-generic, is reachable). The runtime's own
            // Measurement<T> already copies the tag span at construction, so the isolation of
            // the caller's source array is the runtime's copy; the collector's own entry-copy
            // mechanism is pinned on the basic record path by MeasurementSnapshotTests
            // (PostEmissionTagArrayRewrite_DoesNotRewriteSnapshot,
            // ReusedTagArray_LaterSlotRewrites_DoNotRewriteEarlierCaptures).
            const string name = "SMALT.Tests.ObservablePull.MultiValueTags";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);

            var sharedValue = new List<string> { "first" };
            var pullCount = 0;
            var sourceArraysA = new List<KeyValuePair<string, object?>[]>();
            var sourceArraysB = new List<KeyValuePair<string, object?>[]>();

            // Typed delegate: the Func<IEnumerable<Measurement<double>>> overload — the
            // tagged-enumerable shape — is the one exercised here; the explicitly typed
            // delegate makes that overload choice unambiguous.
            Func<IEnumerable<Measurement<double>>> observeMulti = () =>
            {
                pullCount++;
                var tagsA = new[]
                {
                    new KeyValuePair<string, object?>("scope", "pull" + pullCount),
                    new KeyValuePair<string, object?>("region", sharedValue),
                };
                var tagsB = new[]
                {
                    new KeyValuePair<string, object?>("scope", "pull" + pullCount),
                    new KeyValuePair<string, object?>("origin", "pair-b"),
                };
                sourceArraysA.Add(tagsA);
                sourceArraysB.Add(tagsB);
                return new[]
                {
                    new Measurement<double>(1.5 * pullCount, tagsA),
                    new Measurement<double>(100.0 * pullCount + 0.5, tagsB),
                };
            };

            meter.CreateObservableGauge("multi", observeMulti, "units", "Multi-value observable.");

            // Pull 1: the two pairs arrive as two fresh records, in order, each with its own
            // value and tag set.
            telemetry.PullObservableInstruments();
            Assert.Equal(2, telemetry.Measurements.Count); // a dropped second element fails here
            var a1 = telemetry.Measurements[0];
            var b1 = telemetry.Measurements[1];

            Assert.Equal(name, a1.MeterName);
            Assert.Equal("multi", a1.InstrumentName);
            Assert.Equal("units", a1.Unit);
            Assert.Equal("Multi-value observable.", a1.Description);
            Assert.IsType<double>(a1.Value);
            Assert.Equal(1.5, a1.Value);
            Assert.Equal(2, a1.Tags.Count);
            Assert.Equal("pull1", a1.Tags["scope"]);
            Assert.Same(sharedValue, a1.Tags["region"]); // the tag value is the caller's object, shared

            Assert.Equal(name, b1.MeterName);
            Assert.Equal("multi", b1.InstrumentName);
            Assert.Equal("units", b1.Unit);
            Assert.Equal("Multi-value observable.", b1.Description);
            Assert.IsType<double>(b1.Value);
            Assert.Equal(100.5, b1.Value);
            Assert.Equal(2, b1.Tags.Count);
            Assert.Equal("pull1", b1.Tags["scope"]);
            Assert.Equal("pair-b", b1.Tags["origin"]);

            // §4 decision (c) on the pulled record: the tag surface is the non-castable
            // read-only snapshot dictionary — no mutable dictionary interface, generic or
            // non-generic, is reachable (the MeasurementSnapshotTests pattern on the basic
            // record path).
            Assert.False(a1.Tags is Dictionary<string, object?>);
            Assert.False(a1.Tags is IDictionary<string, object?>);
            Assert.False(a1.Tags is IDictionary);
            Assert.False(a1.Tags is ICollection);
            Assert.False(a1.Tags is ICollection<KeyValuePair<string, object?>>);
            Assert.False(a1.Tags.Keys is ICollection);
            Assert.False(a1.Tags.Keys is ICollection<string>);
            Assert.False(a1.Tags.Values is ICollection);
            Assert.False(a1.Tags.Values is ICollection<object?>);
            Assert.False(b1.Tags is IDictionary);
            Assert.False(b1.Tags is ICollection);

            // The caller mutates the shared value object AND rewrites the pull-1 source tag
            // arrays. The value mutation is visible through the captured records (value
            // sharing, §4 b); the entry rewrites affect only the caller's storage — the
            // captured records keep their emission-time entries (the contract pin above).
            sharedValue.Add("second");
            sourceArraysA[0][1] = new KeyValuePair<string, object?>("region", "detached");
            sourceArraysB[0][0] = new KeyValuePair<string, object?>("scope", "rewritten");

            // Pull 2: fresh records carrying the pull-2 values and entries — the pull
            // re-invokes the MeasureFunc and delivers the CURRENT pairs (§6: no accumulation,
            // delta or deduplication).
            telemetry.PullObservableInstruments();
            Assert.Equal(4, telemetry.Measurements.Count);
            var a2 = telemetry.Measurements[2];
            var b2 = telemetry.Measurements[3];

            Assert.Equal(3.0, a2.Value);
            Assert.Equal("pull2", a2.Tags["scope"]);
            Assert.Same(sharedValue, a2.Tags["region"]); // the same shared value object, fresh record
            Assert.Equal(200.5, b2.Value);
            Assert.Equal("pull2", b2.Tags["scope"]);
            Assert.Equal("pair-b", b2.Tags["origin"]);

            // The pull-1 records: entries fixed at emission (the source-array rewrites did
            // not reach them, and pull 2's distinct entries did not rewrite them), the
            // shared value object followed.
            Assert.Equal(1.5, a1.Value);
            Assert.Equal("pull1", a1.Tags["scope"]);
            Assert.Same(sharedValue, a1.Tags["region"]);
            Assert.Equal(new[] { "first", "second" }, Assert.IsType<List<string>>(a1.Tags["region"]));
            Assert.Equal(100.5, b1.Value);
            Assert.Equal("pull1", b1.Tags["scope"]);
            Assert.Equal("pair-b", b1.Tags["origin"]);
        }
    }
}
