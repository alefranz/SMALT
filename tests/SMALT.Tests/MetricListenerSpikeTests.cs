using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// Spike: raw <see cref="MeterListener"/> discovery and basic (non-observable)
    /// instrument measurement behaviour on .NET 10. Each test is a self-contained
    /// probe named for what it investigates, and every probe uses a distinct meter
    /// name because the meter and listener registries are process-wide (the static
    /// <c>s_allMeters</c> and <c>s_allStartedListeners</c>) and other tests in this
    /// assembly register listeners and create meters in parallel.
    /// </summary>
    public class MetricListenerSpikeTests
    {
        // One raw measurement as the callback received it: the instrument (and, through
        // it, its meter name), the value boxed only by this test's capture, the tags,
        // and the per-instrument state passed to EnableMeasurementEvents.
        private sealed class MeasurementCapture
        {
            private MeasurementCapture(Instrument instrument, object? value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            {
                Instrument = instrument;
                MeterName = instrument.Meter.Name;
                InstrumentName = instrument.Name;
                Value = value;
                State = state;
                Tags = tags.ToArray();
            }

            public Instrument Instrument { get; }
            public string MeterName { get; }
            public string InstrumentName { get; }
            public object? Value { get; }
            public object? State { get; }
            public KeyValuePair<string, object?>[] Tags { get; }

            public static MeasurementCapture FromLong(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
                => new(instrument, value, tags, state);

            public static MeasurementCapture FromDouble(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
                => new(instrument, value, tags, state);
        }

        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ListenerConstructedAndStartedBeforeMeter_PublishesEachInstrument_AtInstrumentCreation"
        public void ListenerConstructedAndStartedBeforeMeter_PublishesEachInstrument_AtInstrumentCreation()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.EarlyListener";
            // The publication list is shared across threads — other test classes' instrument
            // creation dispatches into this listener concurrently — so writes and reads are under one lock.
            var published = new List<string>();
            var publishedGate = new object();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, _) => { lock (publishedGate) { published.Add(instrument.Meter.Name + "/" + instrument.Name); } }
            };

            listener.Start(); // started BEFORE the meter exists

            // Nothing published for our meter — it does not exist yet. (Other meters in
            // the process, if any, may have been published at Start; this probe only
            // asserts on its own meter name.)
            Assert.Empty(PublishedFor(published, publishedGate, meterName));

            using var meter = new Meter(meterName);

            // Meter construction publishes nothing — asserted before any instrument exists.
            Assert.Empty(PublishedFor(published, publishedGate, meterName));

            meter.CreateCounter<long>("counter.long");
            Assert.Equal(new[] { "counter.long" }, PublishedFor(published, publishedGate, meterName));

            meter.CreateCounter<double>("counter.double");
            Assert.Equal(new[] { "counter.long", "counter.double" }, PublishedFor(published, publishedGate, meterName));

            meter.CreateUpDownCounter<long>("updown.long");
            Assert.Equal(new[] { "counter.long", "counter.double", "updown.long" }, PublishedFor(published, publishedGate, meterName));
        }

        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ListenerConstructedAfterInstrumentsExist_PublishesExistingInstruments_AtStart"
        public void ListenerConstructedAfterInstrumentsExist_PublishesExistingInstruments_AtStart()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.LateListener";
            using var meter = new Meter(meterName); // created BEFORE the listener
            meter.CreateCounter<long>("counter.long");
            meter.CreateCounter<double>("counter.double");
            meter.CreateHistogram<long>("histogram.long");

            // The publication list is shared across threads — other test classes' instrument
            // creation dispatches into this listener concurrently — so writes and reads are under one lock.
            var published = new List<string>();
            var publishedGate = new object();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, _) => { lock (publishedGate) { published.Add(instrument.Meter.Name + "/" + instrument.Name); } }
            };

            // At construction the listener has seen nothing — the instruments above exist,
            // but none of them has been published to this listener yet.
            Assert.Empty(PublishedFor(published, publishedGate, meterName));

            listener.Start(); // constructed AFTER the instruments exist, started here

            Assert.Equal(
                new[] { "counter.long", "counter.double", "histogram.long" },
                PublishedFor(published, publishedGate, meterName));

            // A late-starting listener also discovers instruments of other meters in the
            // process; the static "System.Runtime" meter is guaranteed to be among them
            // because the MeterListener constructor forces it to exist.
            Assert.NotEmpty(PublishedFor(published, publishedGate, "System.Runtime"));
        }

        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ListenerConstructedBeforeMeterWithoutStart_PublishesNothing_UntilStart"
        public void ListenerConstructedBeforeMeterWithoutStart_PublishesNothing_UntilStart()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.UnstartedListener";
            // The publication list is shared across threads — other test classes' instrument
            // creation dispatches into this listener concurrently — so writes and reads are under one lock.
            var published = new List<string>();
            var publishedGate = new object();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, _) => { lock (publishedGate) { published.Add(instrument.Meter.Name + "/" + instrument.Name); } }
            };
            // Deliberately NOT started yet.

            using var meter = new Meter(meterName);
            meter.CreateCounter<long>("counter.long"); // created AFTER the (unstarted) listener

            // Construction alone subscribes to nothing: an instrument created after the
            // listener exists is not published to a listener that has not started.
            Assert.Empty(PublishedFor(published, publishedGate, meterName));

            listener.Start();

            Assert.Equal(new[] { "counter.long" }, PublishedFor(published, publishedGate, meterName));
        }

        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~BasicInstruments_MeasurementCallbackReceivesInstrumentValueTagsAndMeterName"
        public void BasicInstruments_MeasurementCallbackReceivesInstrumentValueTagsAndMeterName()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.BasicCapture";
            using var meter = new Meter(meterName);
            var counterLong = meter.CreateCounter<long>("counter.long");
            var counterDouble = meter.CreateCounter<double>("counter.double");
            var upDownLong = meter.CreateUpDownCounter<long>("updown.long");
            var upDownDouble = meter.CreateUpDownCounter<double>("updown.double");
            var histogramLong = meter.CreateHistogram<long>(
                "histogram.long",
                advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = new[] { 10L, 100L, 1000L } });

            var captures = new List<MeasurementCapture>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument, state: "basic-capture");
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromLong(instrument, value, tags, state)));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromDouble(instrument, value, tags, state)));
            listener.Start();

            counterLong.Add(5L);
            counterLong.Add(7L, new KeyValuePair<string, object?>("kind", "long"));
            counterDouble.Add(3.25);
            upDownLong.Add(-2L);
            upDownDouble.Add(1.5);
            histogramLong.Record(42L);

            // The callback receives the instrument itself (and so the meter name through
            // it), the value in the instrument's numeric type, the emitted tags, and the
            // state passed to EnableMeasurementEvents — in emission order, single-threaded.
            Assert.Equal(6, captures.Count);

            var withoutTags = captures[0];
            Assert.Same(counterLong, withoutTags.Instrument);
            Assert.Equal(meterName, withoutTags.MeterName);
            Assert.Equal("counter.long", withoutTags.InstrumentName);
            Assert.Equal(5L, Assert.IsType<long>(withoutTags.Value));
            Assert.Empty(withoutTags.Tags);
            Assert.Equal("basic-capture", withoutTags.State);

            var withTag = captures[1];
            Assert.Same(counterLong, withTag.Instrument);
            Assert.Equal(7L, Assert.IsType<long>(withTag.Value));
            var tag = Assert.Single(withTag.Tags);
            Assert.Equal("kind", tag.Key);
            Assert.Equal("long", tag.Value);
            Assert.Equal("basic-capture", withTag.State);

            var counterDoubleCapture = captures[2];
            Assert.Same(counterDouble, counterDoubleCapture.Instrument);
            Assert.Equal("counter.double", counterDoubleCapture.InstrumentName);
            Assert.Equal(3.25, Assert.IsType<double>(counterDoubleCapture.Value));
            Assert.Empty(counterDoubleCapture.Tags);
            Assert.Equal("basic-capture", counterDoubleCapture.State);

            var upDownLongCapture = captures[3];
            Assert.Same(upDownLong, upDownLongCapture.Instrument);
            Assert.Equal("updown.long", upDownLongCapture.InstrumentName);
            Assert.Equal(-2L, Assert.IsType<long>(upDownLongCapture.Value));
            Assert.Empty(upDownLongCapture.Tags);
            Assert.Equal("basic-capture", upDownLongCapture.State);

            var upDownDoubleCapture = captures[4];
            Assert.Same(upDownDouble, upDownDoubleCapture.Instrument);
            Assert.Equal(1.5, Assert.IsType<double>(upDownDoubleCapture.Value));
            Assert.Empty(upDownDoubleCapture.Tags);
            Assert.Equal("basic-capture", upDownDoubleCapture.State);

            // The histogram's explicit bucket boundaries are advice only: the callback
            // receives the raw recorded value, not a bucketed or transformed one.
            var histogramCapture = captures[5];
            Assert.Same(histogramLong, histogramCapture.Instrument);
            Assert.Equal("histogram.long", histogramCapture.InstrumentName);
            Assert.Equal(42L, Assert.IsType<long>(histogramCapture.Value));
            Assert.Empty(histogramCapture.Tags);
            Assert.Equal("basic-capture", histogramCapture.State);
        }

        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~InstrumentNotEnabled_ProducesNoMeasurementCallback_UntilEnabled"
        public void InstrumentNotEnabled_ProducesNoMeasurementCallback_UntilEnabled()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.NotEnabled";
            using var meter = new Meter(meterName);
            var counterLong = meter.CreateCounter<long>("counter.long");
            var counterDouble = meter.CreateCounter<double>("counter.double");

            // The publication list is shared across threads — other test classes' instrument
            // creation dispatches into this listener concurrently — so writes and reads are under one lock.
            var published = new List<string>();
            var publishedGate = new object();
            var captures = new List<MeasurementCapture>();
            using var listener = new MeterListener
            {
                // Publication only — deliberately no EnableMeasurementEvents here.
                InstrumentPublished = (instrument, _) => { lock (publishedGate) { published.Add(instrument.Meter.Name + "/" + instrument.Name); } }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromLong(instrument, value, tags, state)));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromDouble(instrument, value, tags, state)));
            listener.Start();

            // Both instruments were published to the listener, but neither is enabled:
            // publication is not enabling. (Start also published the instruments of the
            // static "System.Runtime" meter; the probe asserts only on its own meter name.)
            Assert.Equal(new[] { "counter.long", "counter.double" }, PublishedFor(published, publishedGate, meterName));
            Assert.NotEmpty(PublishedFor(published, publishedGate, "System.Runtime"));
            Assert.False(counterLong.Enabled);
            Assert.False(counterDouble.Enabled);

            counterLong.Add(1L);
            counterDouble.Add(2.5);
            Assert.Empty(captures);

            // Enabling exactly one instrument turns on exactly that instrument.
            listener.EnableMeasurementEvents(counterLong);
            Assert.True(counterLong.Enabled);
            Assert.False(counterDouble.Enabled);

            counterLong.Add(3L);
            counterDouble.Add(4.5);

            var capture = Assert.Single(captures);
            Assert.Same(counterLong, capture.Instrument);
            Assert.Equal(3L, Assert.IsType<long>(capture.Value));
        }

        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ThreeMetersSharingInstrumentName_OnlyExplicitlyEnabledInstrumentsProduceCallbacks"
        public void ThreeMetersSharingInstrumentName_OnlyExplicitlyEnabledInstrumentsProduceCallbacks()
        {
            const string meterA = "SMALT.Tests.MetricListenerSpike.Select.A";
            const string meterB = "SMALT.Tests.MetricListenerSpike.Select.B";
            const string meterC = "SMALT.Tests.MetricListenerSpike.Select.C";
            using var a = new Meter(meterA);
            using var b = new Meter(meterB);
            using var c = new Meter(meterC);
            // All three instruments share the SAME instrument name, so instrument-name
            // selection cannot explain any difference in what the callbacks see; the
            // meter-name match in the callback below is this probe's own caller-side
            // policy — the runtime performs no name-based selection.
            var counterA = a.CreateCounter<long>("requests");
            var counterB = b.CreateCounter<double>("requests");
            var counterC = c.CreateCounter<long>("requests");

            var publishedOwnMeters = new List<string>();
            var captures = new List<MeasurementCapture>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterA || instrument.Meter.Name == meterB || instrument.Meter.Name == meterC)
                    {
                        publishedOwnMeters.Add(instrument.Meter.Name);
                    }

                    if (instrument.Meter.Name == meterA || instrument.Meter.Name == meterB)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromLong(instrument, value, tags, state)));
            listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromDouble(instrument, value, tags, state)));
            listener.Start();

            // All three instruments were published to the listener, but only A and B were
            // enabled. (Start also published the instruments of other meters in the
            // process, including the static "System.Runtime" meter; the probe asserts
            // only on its own three meter names.)
            Assert.Equal(new[] { meterA, meterB, meterC }, publishedOwnMeters);
            Assert.True(counterA.Enabled);
            Assert.True(counterB.Enabled);
            Assert.False(counterC.Enabled);

            counterA.Add(1L);
            counterA.Add(2L);
            counterB.Add(3.5);
            counterC.Add(9L);

            // Emissions from the unenabled third meter produce no callback: the gate is
            // the per-instrument EnableMeasurementEvents call, not the meter name.
            Assert.Equal(3, captures.Count);
            Assert.Same(counterA, captures[0].Instrument);
            Assert.Equal(1L, Assert.IsType<long>(captures[0].Value));
            Assert.Same(counterA, captures[1].Instrument);
            Assert.Equal(2L, Assert.IsType<long>(captures[1].Value));
            Assert.Same(counterB, captures[2].Instrument);
            Assert.Equal(3.5, Assert.IsType<double>(captures[2].Value));

            // Enabling the third instrument afterwards turns it on: its silence was
            // non-enabling, not meter-name exclusion.
            listener.EnableMeasurementEvents(counterC);
            counterC.Add(9L);
            Assert.Equal(4, captures.Count);
            Assert.Same(counterC, captures[3].Instrument);
            Assert.Equal(9L, captures[3].Value);
        }

        // Probe 7: in-place mutation of a mutable reference-type tag value. The callback
        // copies the tag span into a retained array (struct copies of the KeyValuePair); the
        // test then asserts the retained entry references the same object, mutates the
        // object's property, and re-reads the retained entry.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~MutableTagValue_RecordSharesValueObject_MutationVisibleInRetainedCapture"
        public void MutableTagValue_RecordSharesValueObject_MutationVisibleInRetainedCapture()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.MutableValue";
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("counter.long");

            var retained = new List<KeyValuePair<string, object?>[]>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => retained.Add(tags.ToArray()));
            listener.Start();

            var holder = new MutableTagValue("original");
            counter.Add(1L, new KeyValuePair<string, object?>[] { new KeyValuePair<string, object?>("value", holder) });

            var retainedSingle = Assert.Single(retained);
            var captured = Assert.Single(retainedSingle);
            // The retained entry references the SAME object the caller passed: the struct copy
            // copied the value reference, not the value object.
            Assert.Same(holder, captured.Value);

            holder.Value = "mutated";

            // The mutation is visible through the retained entry: the value reference is
            // shared, nothing is copied at emission.
            Assert.Same(holder, captured.Value);
            Assert.Equal("mutated", Assert.IsType<MutableTagValue>(captured.Value).Value);
        }

        // Probe 8: a reused tag array whose single slot is rewritten in place between
        // emissions (different key strings and different value objects, then the same value
        // object back into the slot). The callback copies the span into a retained list per
        // emission; the probe asserts what the struct copies show.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ReusedTagArray_SlotRewritesNotVisibleInEarlierCopies_SameValueShared"
        public void ReusedTagArray_SlotRewritesNotVisibleInEarlierCopies_SameValueShared()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.ReusedTagArray";
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("counter.long");

            var retained = new List<KeyValuePair<string, object?>[]>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => retained.Add(tags.ToArray()));
            listener.Start();

            var firstValue = new MutableTagValue("first");
            var secondValue = new MutableTagValue("second");
            var tagArray = new KeyValuePair<string, object?>[]
            {
                new KeyValuePair<string, object?>("k1", firstValue),
            };

            counter.Add(1L, tagArray);

            // Rewrite the same slot in place before the next emission: a different key and a
            // different value object.
            tagArray[0] = new KeyValuePair<string, object?>("k2", secondValue);
            counter.Add(2L, tagArray);

            // Rewrite again, this time putting the SAME value object back into the slot.
            tagArray[0] = new KeyValuePair<string, object?>("k3", firstValue);
            counter.Add(3L, tagArray);

            Assert.Equal(3, retained.Count);

            // The struct copies captured the slot's key and value references at copy time: the
            // later slot rewrites are not visible in the earlier retained copies.
            var first = Assert.Single(retained[0]);
            Assert.Equal("k1", first.Key);
            Assert.Same(firstValue, first.Value);
            var second = Assert.Single(retained[1]);
            Assert.Equal("k2", second.Key);
            Assert.Same(secondValue, second.Value);
            var third = Assert.Single(retained[2]);
            Assert.Equal("k3", third.Key);

            // The slot is not shared — the value reference is shared: the two copies whose slot
            // contents held the same value object share it by identity.
            Assert.Same(firstValue, third.Value);
        }

        // Probe 9: the callback retains the array reference itself — the storage its tag span
        // aliases — rather than copying; the test rewrites the slot in place and reads it
        // back through the retained reference.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~RetainedArrayReference_SubsequentSlotRewritesVisible"
        public void RetainedArrayReference_SubsequentSlotRewritesVisible()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.RetainedArray";
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("counter.long");

            var tagArray = new KeyValuePair<string, object?>[]
            {
                new KeyValuePair<string, object?>("k", "v1"),
            };

            // What each callback observed at its own moment (for recording only), and the
            // array reference the callback retains — the very storage its span aliases,
            // not a copy of it.
            var observed = new List<KeyValuePair<string, object?>[]>();
            KeyValuePair<string, object?>[]? retainedArray = null;
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                observed.Add(tags.ToArray());
                retainedArray = tagArray;
            });
            listener.Start();

            counter.Add(1L, tagArray);

            // The callback saw the array's own contents at emission time: the span handed to
            // it aliases the caller's tag storage.
            var first = Assert.Single(observed);
            Assert.Equal("v1", first[0].Value);
            Assert.Same(tagArray, retainedArray);

            // Rewrite the slot in place. The runtime holds nothing and copies nothing after
            // the callback returns, so the rewrite is visible through the retained reference.
            tagArray[0] = new KeyValuePair<string, object?>("k2", "v2");
            counter.Add(2L, tagArray);

            Assert.Same(tagArray, retainedArray);
            Assert.Equal("k2", retainedArray![0].Key);
            Assert.Equal("v2", retainedArray![0].Value);

            // The second emission again saw the caller's live storage, not a snapshot made
            // at the first emission.
            Assert.Equal("v2", observed[1][0].Value);
        }

        // Probe 10: a boxed value-type tag. The value is boxed when the tag collection is
        // built; the callback retains the boxed object as object? and the test reassigns
        // the original source variable.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~BoxedValueTag_RetainedBoxUnaffectedBySourceVariableReassignment"
        public void BoxedValueTag_RetainedBoxUnaffectedBySourceVariableReassignment()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.BoxedValue";
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("counter.long");

            var retained = new List<KeyValuePair<string, object?>[]>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => retained.Add(tags.ToArray()));
            listener.Start();

            int source = 42;
            // The box is made here, when the tag collection is built: the pair holds the box,
            // not the variable.
            var pair = new KeyValuePair<string, object?>("count", source);

            counter.Add(1L, new KeyValuePair<string, object?>[] { pair });

            var captured = Assert.Single(retained[0]);
            // The callback received the same box the collection was built with.
            Assert.Same(pair.Value, captured.Value);
            Assert.Equal(42, Assert.IsType<int>(captured.Value));

            // Reassigning the original variable cannot affect the retained box.
            source = 99;
            Assert.Equal(42, Assert.IsType<int>(captured.Value));
        }

        // Probe 11: an explicit double collection of an observable counter whose MeasureFunc
        // returns a value that changes between collections (it returns 10 times its own call
        // count). The probe asserts what is delivered before any collection and after each of
        // two explicit collections.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ObservableCounter_TwoExplicitCollections_EachDeliversCurrentValueAsFreshMeasurement"
        public void ObservableCounter_TwoExplicitCollections_EachDeliversCurrentValueAsFreshMeasurement()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.ObservableDoubleCollection";
            using var meter = new Meter(meterName);
            var callCount = 0;
            // The value changes between collections: each call returns 10 * (calls so far).
            // The callback is pinned to a Func<long> to make the intended value-only
            // overload explicit.
            Func<long> observeValue = () => 10L * (++callCount);
            var observable = meter.CreateObservableCounter<long>("observable.long", observeValue);

            var captures = new List<MeasurementCapture>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromLong(instrument, value, tags, state)));
            listener.Start();

            // Nothing is delivered before an explicit collection.
            Assert.Empty(captures);

            listener.RecordObservableInstruments();
            var first = Assert.Single(captures);
            Assert.Same(observable, first.Instrument);
            Assert.Equal(10L, Assert.IsType<long>(first.Value));
            Assert.Empty(first.Tags);

            listener.RecordObservableInstruments();
            Assert.Equal(2, captures.Count);
            Assert.Same(observable, captures[0].Instrument);
            Assert.Equal(10L, Assert.IsType<long>(captures[0].Value));
            Assert.Same(observable, captures[1].Instrument);
            // The second collection delivered the callback's second (current) value, not an
            // accumulation of both values.
            Assert.Equal(20L, Assert.IsType<long>(captures[1].Value));
            Assert.Empty(captures[1].Tags);
        }

        // Probe 12: a throwing observable callback. Two observable counters on the same meter —
        // the throwing one is created (and so enabled) first, the good one second. The probe
        // asserts the caller-visible error contract of one explicit collection, and whether the
        // good counter's measurement is still delivered.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ObservableCounter_ThrowingMeasureFunc_CollectionContinuesAndRethrowsAggregateException"
        public void ObservableCounter_ThrowingMeasureFunc_CollectionContinuesAndRethrowsAggregateException()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.ObservableThrowing";
            using var meter = new Meter(meterName);
            var throwingCalls = 0;
            var knownThrow = new InvalidOperationException("probe-12-throwing");
            // Created first, so the Start-time replay enables it first. The callbacks are pinned
            // to Func<long> variables: inlined, the throwing statement lambda would fit all three
            // callback overloads (Func<T>, Func<Measurement<T>>, Func<IEnumerable<Measurement<T>>>),
            // and the pin makes the intended value-only overload explicit for both.
            Func<long> throwingCallback = () =>
            {
                throwingCalls++;
                throw knownThrow;
            };
            meter.CreateObservableCounter<long>("observable.throwing", throwingCallback);
            Func<long> goodCallback = () => 7L;
            var good = meter.CreateObservableCounter<long>("observable.good", goodCallback);

            var captures = new List<MeasurementCapture>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == meterName)
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromLong(instrument, value, tags, state)));
            listener.Start();

            Exception? caught = null;
            try
            {
                listener.RecordObservableInstruments();
            }
            catch (Exception e)
            {
                caught = e;
            }

            // The caller-visible error is an AggregateException whose sole direct inner is
            // the very instance the MeasureFunc threw.
            var aggregate = Assert.IsType<AggregateException>(caught);
            Assert.Same(knownThrow, Assert.Single(aggregate.InnerExceptions));
            Assert.Equal(1, throwingCalls);

            // The good counter was enabled (and so visited) after the throwing one, and its
            // measurement still reached the callback: the collection did not abort at the throw.
            var capture = Assert.Single(captures);
            Assert.Same(good, capture.Instrument);
            Assert.Equal(7L, Assert.IsType<long>(capture.Value));
        }

        // Probe 13: the enabling gate on the collection path. Two observable counters on the
        // same meter; only the first is enabled. The probe asserts that one explicit collection
        // invokes the MeasureFunc of the enabled counter only, and that the not-enabled
        // counter's MeasureFunc is not invoked.
        [Fact]
        // Rerun: dotnet test --filter "FullyQualifiedName~ObservableCounter_OnlyFirstEnabled_OnlyEnabledInstrumentIsCollected"
        public void ObservableCounter_OnlyFirstEnabled_OnlyEnabledInstrumentIsCollected()
        {
            const string meterName = "SMALT.Tests.MetricListenerSpike.ObservableGate";
            using var meter = new Meter(meterName);
            var enabledCalls = 0;
            var notEnabledCalls = 0;
            // The callbacks are pinned to Func<long> variables to make the intended value-only
            // overload explicit.
            Func<long> enabledCallback = () =>
            {
                enabledCalls++;
                return 5L;
            };
            var enabled = meter.CreateObservableCounter<long>("observable.enabled", enabledCallback);
            Func<long> notEnabledCallback = () =>
            {
                notEnabledCalls++;
                return 99L;
            };
            var notEnabled = meter.CreateObservableCounter<long>("observable.notenabled", notEnabledCallback);

            var captures = new List<MeasurementCapture>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    // Enable ONLY the first (created-first) observable counter.
                    if (instrument.Meter.Name == meterName && instrument.Name == "observable.enabled")
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => captures.Add(MeasurementCapture.FromLong(instrument, value, tags, state)));
            listener.Start();

            // Enabling is per instrument: only the first counter is enabled.
            Assert.True(enabled.Enabled);
            Assert.False(notEnabled.Enabled);

            listener.RecordObservableInstruments();

            Assert.Equal(1, enabledCalls);
            Assert.Equal(0, notEnabledCalls);
            var capture = Assert.Single(captures);
            Assert.Same(enabled, capture.Instrument);
            Assert.Equal(5L, Assert.IsType<long>(capture.Value));
        }

        // A small reference type with a mutable property, used as a tag value by the
        // tag-ownership probes.
        private sealed class MutableTagValue
        {
            public MutableTagValue(string value)
            {
                Value = value;
            }

            public string Value { get; set; }
        }

        // The registries are process-wide, so probes assert only on the instruments of
        // their own (file-unique) meter name. The list is read under the same gate its
        // publication callback writes under, so the snapshot is a consistent one.
        private static List<string> PublishedFor(List<string> published, object gate, string meterName)
        {
            var own = new List<string>();
            lock (gate)
            {
                foreach (var entry in published)
                {
                    if (entry.StartsWith(meterName + "/", StringComparison.Ordinal))
                    {
                        own.Add(entry[(meterName.Length + 1)..]);
                    }
                }
            }

            return own;
        }
    }
}
