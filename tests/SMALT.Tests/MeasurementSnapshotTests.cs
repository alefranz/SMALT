using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M2-01: measurement recording and the §4 snapshot decisions on the measurement side.
    /// Each test is a self-contained consumer scenario using a distinct meter name, because
    /// the meter and listener registries are process-wide (the static <c>s_allMeters</c> and
    /// <c>s_allStartedListeners</c>) and other tests in this assembly register listeners and
    /// create meters in parallel. The record path dispatches the measurement callbacks
    /// synchronously on the emitting thread before the record call returns (spike probes 4
    /// and 10), so the single-threaded scenarios — and the awaited-producer scenario, whose
    /// task completion publishes the emission to the awaiter — are deterministic without
    /// timing. The decisions these tests exercise are recorded in docs/design/api-decision.md
    /// §4.
    /// </summary>
    public class MeasurementSnapshotTests
    {
        // ---- Repeated values: identity, original type and value, unit, description, tags ----

        [Fact]
        public void RepeatedValues_EachMeasurementPreservesIdentityOriginalTypeValueAndTags()
        {
            // Repeated emissions from a counter, an up-down counter and a histogram: each
            // emission is one raw measurement carrying the instrument's identity (meter name,
            // name, unit, description), the value in its original numeric type, and the
            // copied tags. Histogram bucket boundaries are advice only (probe 4): the
            // measurement arrives as the raw recorded value, not a bucket index.
            const string name = "SMALT.Tests.MeasurementSnapshot.RepeatedValues";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);

            var counter = meter.CreateCounter<long>("orders.processed", "orders", "Orders processed.");
            var upDown = meter.CreateUpDownCounter<int>("queue.depth", "items", "Current queue depth.");
            var histogram = meter.CreateHistogram<double>("request.duration", unit: "s", description: "Request duration.",
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = new[] { 0.5, 1.0, 5.0 } });

            counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));
            counter.Add(7);
            upDown.Add(3);
            upDown.Add(-4);
            histogram.Record(42.5);
            histogram.Record(0.5);

            var measurements = telemetry.Measurements;
            Assert.Equal(6, measurements.Count);

            Assert.Equal(name, measurements[0].MeterName);
            Assert.Equal("orders.processed", measurements[0].InstrumentName);
            Assert.Equal("orders", measurements[0].Unit);
            Assert.Equal("Orders processed.", measurements[0].Description);
            Assert.IsType<long>(measurements[0].Value);
            Assert.Equal(5L, measurements[0].Value);
            Assert.Equal("standard", measurements[0].Tags["order.type"]);
            Assert.Single(measurements[0].Tags);

            Assert.Equal("orders.processed", measurements[1].InstrumentName);
            Assert.IsType<long>(measurements[1].Value);
            Assert.Equal(7L, measurements[1].Value);
            Assert.Empty(measurements[1].Tags); // the no-tag emission: the shared empty tag array

            Assert.Equal("queue.depth", measurements[2].InstrumentName);
            Assert.Equal("items", measurements[2].Unit);
            Assert.Equal("Current queue depth.", measurements[2].Description);
            Assert.IsType<int>(measurements[2].Value);
            Assert.Equal(3, measurements[2].Value);

            Assert.Equal("queue.depth", measurements[3].InstrumentName);
            Assert.IsType<int>(measurements[3].Value);
            Assert.Equal(-4, measurements[3].Value);

            // Probe 4: the explicit bucket boundaries {0.5, 1.0, 5.0} are advice only — the
            // measurement arrives as the raw recorded value, with no bucketing on the path.
            Assert.Equal("request.duration", measurements[4].InstrumentName);
            Assert.Equal("s", measurements[4].Unit);
            Assert.Equal("Request duration.", measurements[4].Description);
            Assert.IsType<double>(measurements[4].Value);
            Assert.Equal(42.5, measurements[4].Value);
            Assert.Empty(measurements[4].Tags);

            Assert.Equal("request.duration", measurements[5].InstrumentName);
            Assert.IsType<double>(measurements[5].Value);
            Assert.Equal(0.5, measurements[5].Value);
        }

        // ---- The supported numeric types ----------------------------------------------------

        [Fact]
        public void SupportedNumericTypes_ArriveWithTheirOriginalType()
        {
            // The seven supported numeric types (spike .NET 10 API notes: the measurement
            // callback is registered per numeric type, and the dispatch boxes/unboxes the
            // value without conversion). Each emission arrives in its instrument's declared
            // type, with no widening — so a regression to a converted or widened value
            // (e.g. long → double, which would lose 9007199254740993) is caught.
            const string name = "SMALT.Tests.MeasurementSnapshot.NumericTypes";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);

            meter.CreateCounter<byte>("metric.byte").Add(255);
            meter.CreateCounter<short>("metric.short").Add(short.MinValue);
            meter.CreateCounter<int>("metric.int").Add(int.MaxValue);
            meter.CreateCounter<long>("metric.long").Add(9007199254740993L);
            meter.CreateCounter<float>("metric.float").Add(3.25f);
            meter.CreateCounter<double>("metric.double").Add(2.75);
            meter.CreateCounter<decimal>("metric.decimal").Add(123456789.0125m);

            var measurements = telemetry.Measurements;
            Assert.Equal(7, measurements.Count);

            Assert.Equal("metric.byte", measurements[0].InstrumentName);
            Assert.IsType<byte>(measurements[0].Value);
            Assert.Equal((byte)255, measurements[0].Value);

            Assert.Equal("metric.short", measurements[1].InstrumentName);
            Assert.IsType<short>(measurements[1].Value);
            Assert.Equal(short.MinValue, measurements[1].Value);

            Assert.Equal("metric.int", measurements[2].InstrumentName);
            Assert.IsType<int>(measurements[2].Value);
            Assert.Equal(int.MaxValue, measurements[2].Value);

            Assert.Equal("metric.long", measurements[3].InstrumentName);
            Assert.IsType<long>(measurements[3].Value);
            Assert.Equal(9007199254740993L, measurements[3].Value);

            Assert.Equal("metric.float", measurements[4].InstrumentName);
            Assert.IsType<float>(measurements[4].Value);
            Assert.Equal(3.25f, measurements[4].Value);

            Assert.Equal("metric.double", measurements[5].InstrumentName);
            Assert.IsType<double>(measurements[5].Value);
            Assert.Equal(2.75, measurements[5].Value);

            Assert.Equal("metric.decimal", measurements[6].InstrumentName);
            Assert.IsType<decimal>(measurements[6].Value);
            Assert.Equal(123456789.0125m, measurements[6].Value);
        }

        // ---- An awaited producer ------------------------------------------------------------

        [Fact]
        public async Task EmissionFromAwaitedWork_IsCapturedAfterAwait()
        {
            // An awaited producer (async emission): the record path dispatches the
            // measurement callbacks synchronously on the emitting thread before Add returns,
            // and the task completion publishes the emission to the awaiter — the measurement
            // side of the completed-activity visibility boundary (api-decision.md §6).
            const string name = "SMALT.Tests.MeasurementSnapshot.Awaited";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("awaited.counter");
            var upDown = meter.CreateUpDownCounter<double>("awaited.updown");

            await Task.Run(() =>
            {
                counter.Add(5, new KeyValuePair<string, object?>("origin", "worker"));
                upDown.Add(1.5);
            });

            var measurements = telemetry.Measurements;
            Assert.Equal(2, measurements.Count);
            Assert.Equal("awaited.counter", measurements[0].InstrumentName);
            Assert.IsType<long>(measurements[0].Value);
            Assert.Equal(5L, measurements[0].Value);
            Assert.Equal("worker", measurements[0].Tags["origin"]);
            Assert.Equal("awaited.updown", measurements[1].InstrumentName);
            Assert.IsType<double>(measurements[1].Value);
            Assert.Equal(1.5, measurements[1].Value);
        }

        // ---- Decision (a): duplicate tag keys collapse to the last value --------------------

        [Fact]
        public void DuplicateTagKeys_CollapseToLastValue()
        {
            // §4 decision (a), the measurement side: the record path passes the caller's tag
            // span through untouched (Instrument.common.cs:94-102), so the span and array
            // overloads deliver duplicate keys as emitted; the entry copy collapses to the
            // last value per key, as on the activity tag surfaces.
            const string name = "SMALT.Tests.MeasurementSnapshot.DuplicateKeys";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("duplicate.tags");

            counter.Add(5, new[]
            {
                new KeyValuePair<string, object?>("dup.key", "first"),
                new KeyValuePair<string, object?>("dup.key", "second"),
            });

            var record = Assert.Single(telemetry.Measurements);
            var tag = Assert.Single(record.Tags);
            Assert.Equal("dup.key", tag.Key);
            Assert.Equal("second", tag.Value);
        }

        // ---- Decision (e): null-key entries are skipped, the measurement is kept ------------

        [Fact]
        public void NullKeyTagEntry_IsSkipped_AndMeasurementKept()
        {
            // §4 decision (e), the measurement side (the B5-class fix): a null key is
            // reachable through the span/array overloads (no key validation on the record
            // path); the pre-M2-01 raw dictionary copy threw from the indexer on the null
            // key, aborting the callback — and with it the whole emission — on the
            // instrument-creating thread. The entry is skipped and the measurement, with
            // every other entry, is kept.
            const string name = "SMALT.Tests.MeasurementSnapshot.NullKey";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("null.key.tag");

            // default(KeyValuePair<string, object?>) carries a null key.
            counter.Add(5, new[]
            {
                default(KeyValuePair<string, object?>),
                new KeyValuePair<string, object?>("kept", "value"),
            });

            var record = Assert.Single(telemetry.Measurements);
            Assert.Equal(5L, record.Value);
            var tag = Assert.Single(record.Tags);
            Assert.Equal("kept", tag.Key);
            Assert.Equal("value", tag.Value);
        }

        // ---- Decision (b): mutable value deep-copying — value sharing is the boundary -------

        [Fact]
        public void MutableTagValues_RemainShared_DocumentedBoundary()
        {
            // §4 decision (b), the measurement side: the entry copy shares the tag value
            // objects with the caller (spike probe 7 — nothing on the record path copies a
            // tag value); a mutable value mutated after emission is visible through the
            // captured record. This is the recorded contract limit, not a defect — the
            // collector does not deep-copy values (decision b).
            const string name = "SMALT.Tests.MeasurementSnapshot.ValueSharing";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("shared.value");

            var sharedValue = new List<string> { "initial" };
            counter.Add(5, new KeyValuePair<string, object?>("shared.list", sharedValue));

            var record = Assert.Single(telemetry.Measurements);
            Assert.Same(sharedValue, record.Tags["shared.list"]);
            sharedValue.Add("mutated-after-emission");
            Assert.Contains("mutated-after-emission", (List<string>)record.Tags["shared.list"]!);
        }

        // ---- Spike probe 8: a reused tag array ----------------------------------------------

        [Fact]
        public void ReusedTagArray_LaterSlotRewrites_DoNotRewriteEarlierCaptures()
        {
            // Spike probe 8, the measurement side: the callback receives a live view of the
            // caller's tag storage; the entry copy made during the callback pins each
            // emission's key and value references, and later slot rewrites are not visible in
            // earlier captures. The value object placed back into the slot is shared by
            // identity with the captures that observed it (the slot is not shared — the value
            // reference is, probe 8's second consequence).
            const string name = "SMALT.Tests.MeasurementSnapshot.SlotReuse";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("slot.reuse");

            var firstValue = new List<string> { "one" };
            var tags = new[] { new KeyValuePair<string, object?>("slot", firstValue) };

            counter.Add(1, tags);
            tags[0] = new KeyValuePair<string, object?>("slot2", "two");
            counter.Add(2, tags);
            tags[0] = new KeyValuePair<string, object?>("slot", firstValue); // the same value object back
            counter.Add(3, tags);

            var measurements = telemetry.Measurements;
            Assert.Equal(3, measurements.Count);
            Assert.Equal("slot", Assert.Single(measurements[0].Tags).Key);
            Assert.Same(firstValue, measurements[0].Tags["slot"]);
            Assert.Equal("slot2", Assert.Single(measurements[1].Tags).Key);
            Assert.Equal("two", measurements[1].Tags["slot2"]);
            Assert.Equal("slot", Assert.Single(measurements[2].Tags).Key);
            Assert.Same(firstValue, measurements[2].Tags["slot"]);
        }

        // ---- Entry isolation: a later rewrite of the caller's storage ------------------------

        [Fact]
        public void PostEmissionTagArrayRewrite_DoesNotRewriteSnapshot()
        {
            // The array overload hands the callback a span aliasing the caller's array
            // (Counter.cs:69; spike probe 9 — the record path copies the caller's storage
            // nowhere), so the copy made during the callback is the only boundary: a later
            // in-place rewrite of the caller's storage cannot rewrite the captured entry.
            const string name = "SMALT.Tests.MeasurementSnapshot.PostEmission";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("post.emission");

            var tags = new[] { new KeyValuePair<string, object?>("order.id", 42) };
            counter.Add(5, tags);

            // The live array really did change — the isolation assertion below must not pass
            // vacuously if the runtime ever stops aliasing the caller's storage.
            tags[0] = new KeyValuePair<string, object?>("late.key", 99);
            Assert.Equal("late.key", tags[0].Key);

            var record = Assert.Single(telemetry.Measurements);
            var tag = Assert.Single(record.Tags);
            Assert.Equal("order.id", tag.Key);
            Assert.Equal(42, tag.Value);
        }

        // ---- Decision (c): container mutability — non-castable read-only surface -------------

        [Fact]
        public void MeasurementTags_AreReadOnlyAndNotCastable()
        {
            // §4 decision (c) and the B1 fix, the measurement side: the pre-M2-01 Tags was
            // the raw copied Dictionary — castable to IDictionary and mutable (its indexer
            // threw on a null key, dropping the measurement, decision e). The surface is the
            // sealed snapshot dictionary: only the read-only interfaces are reachable, so no
            // cast — generic or non-generic, through SyncRoot or the key/value views — can
            // reach the backing storage.
            const string name = "SMALT.Tests.MeasurementSnapshot.ContainerMutability";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("container.tag");

            counter.Add(5, new[]
            {
                new KeyValuePair<string, object?>("order.id", 42),
                new KeyValuePair<string, object?>("other", "value"),
            });

            var record = Assert.Single(telemetry.Measurements);

            Assert.False(record.Tags is Dictionary<string, object?>);
            Assert.False(record.Tags is IDictionary<string, object?>);
            Assert.False(record.Tags is IDictionary);
            Assert.False(record.Tags is ICollection);
            Assert.False(record.Tags.Keys is ICollection);
            Assert.False(record.Tags.Keys is ICollection<string>);
            Assert.False(record.Tags.Values is ICollection);
            Assert.False(record.Tags.Values is ICollection<object?>);

            // Attempt every previously-leaking mutation path. The type checks above fail first
            // if a regression re-exposes a mutable interface; these conditional attempts are a
            // second layer — if the type checks are ever weakened and a cast succeeds, the
            // mutation below runs, and the integrity assertions that follow must still hold.
            if (record.Tags is ICollection tagsCollection && tagsCollection.SyncRoot is IDictionary tagsBacking)
            {
                tagsBacking["order.id"] = 999;
                tagsBacking.Add("intruder", 1);
            }
            if (record.Tags.Keys is ICollection keysCollection && keysCollection.SyncRoot is IDictionary keysBacking)
            {
                keysBacking["order.id"] = 999;
            }
            if (record.Tags.Values is ICollection valuesCollection && valuesCollection.SyncRoot is IDictionary valuesBacking)
            {
                valuesBacking["order.id"] = 999;
            }

            // The held snapshot entries are unaffected, and the key/value views still
            // enumerate the copied entries.
            Assert.Equal(42, record.Tags["order.id"]);
            Assert.Equal(2, record.Tags.Count);
            Assert.Equal("value", record.Tags["other"]);
            Assert.Contains("order.id", record.Tags.Keys);
            Assert.Contains("other", record.Tags.Keys);
            Assert.Contains(42, record.Tags.Values);
            Assert.Contains("value", record.Tags.Values);
        }
    }
}
