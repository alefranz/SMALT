using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SMALT
{
    /// <summary>
    /// Captures completed activities from explicitly selected named <see cref="ActivitySource"/>s
    /// and raw measurements emitted by instruments of explicitly selected named <see cref="Meter"/>s —
    /// the observable instruments' values on an explicit <see cref="PullObservableInstruments"/> pull.
    /// Disposing the collector stops capture.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Selection is by exact (ordinal) name; several names are unioned, and frozen when
    /// configuration completes: <see cref="Create"/> copies the selected names, so mutating
    /// the options instance afterwards has no effect on capture (api-decision.md §3). Each
    /// listener is created and registered only when at least one item of its signal is
    /// selected: an activity listener when at least one activity source is selected, a
    /// meter listener when at least one meter is selected (api-decision.md §1). Activities
    /// are captured when they stop; an unfinished activity is not captured. Sampling uses
    /// <see cref="ActivitySamplingResult.AllData"/> for both context and parent-id starts,
    /// so the collector requests full data without setting the
    /// <see cref="Activity.Recorded"/> flag.
    /// </para>
    /// <para>
    /// Disposal unregisters the listeners, stops sampling and stops capturing new activities on
    /// both .NET 10 and .NET 11, does not drain callbacks already in flight, and does not clear
    /// records already captured. A stop dispatch already in flight at disposal for an activity
    /// started while this collector was active may still append a record after
    /// <see cref="Dispose"/> returns (the guarantee is the observed listener snapshot, not
    /// real-time ordering, on both runtimes). Even when an <see cref="ActivitySource"/>
    /// construction races <see cref="Dispose"/> on .NET 10 and retains a stale reference to the
    /// disposed <see cref="ActivityListener"/> (which .NET 11's constructor sweeps off), this
    /// collector declines new attachments once disposal begins, returns
    /// <see cref="ActivitySamplingResult.None"/> from sampling callbacks, and skips capturing
    /// activities that were not started while the collector was active. See
    /// docs/design/api-decision.md §5.
    /// </para>
    /// <para>
    /// <see cref="Clear"/> discards the records captured so far while the listeners and the frozen
    /// selection stay active, so a test can drop setup captures between phases of one scenario.
    /// See docs/design/api-decision.md §5 (the clear bullet).
    /// </para>
    /// </remarks>
    public sealed class TestTelemetryCollector : IDisposable
    {
        private static readonly object s_activeActivityMarker = new();

        private readonly object _gate = new();
        private readonly List<ActivityRecord> _activities = new();
        private readonly List<MeasurementRecord> _measurements = new();
        private TaskCompletionSource? _changed;
        private int _disposed;
        private ActivityListener? _listener;
        private MeterListener? _meterListener;

        private TestTelemetryCollector(Action<TestTelemetryOptions> configure)
        {
            if (configure == null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            var options = new TestTelemetryOptions();
            configure(options);

            // Freeze the selection so a retained options instance cannot change listener
            // registration or matching after configuration.
            var sourceNames = new HashSet<string>(options.ActivitySources, StringComparer.Ordinal);
            var meterNames = new HashSet<string>(options.Meters, StringComparer.Ordinal);

            // Lazy listener creation (api-decision.md §1): the activity listener is created
            // and registered only when at least one activity source is selected in the frozen
            // snapshot. With no selection there is no process-wide activity listener at all.
            if (sourceNames.Count > 0)
            {
                // Weakly tracks activities started while this collector was active so that,
                // after Dispose sets _disposed, an in-flight stop callback for an activity
                // started before disposal can still append (§5), while any new activity
                // started after disposal — including on an ActivitySource that raced
                // DetachListener on .NET 10 and retained a stale reference to _listener —
                // is neither sampled nor captured. Weak keys ensure unfinished activities
                // are never rooted by the collector.
                var startedWhileActive = new ConditionalWeakTable<Activity, object>();

                _listener = new ActivityListener
                {
                    ShouldListenTo = source =>
                        Volatile.Read(ref _disposed) == 0 && sourceNames.Contains(source.Name),
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                        Volatile.Read(ref _disposed) == 0
                            ? ActivitySamplingResult.AllData
                            : ActivitySamplingResult.None,
                    // Mirror the Sample decision for parent-id starts (api-decision.md §3).
                    // The runtime consults SampleUsingParentId when it is present and falls
                    // back to Sample only for a W3C resolved id format; setting it to AllData
                    // also covers hierarchical parent-id starts, without setting Recorded.
                    SampleUsingParentId = (ref ActivityCreationOptions<string> _) =>
                        Volatile.Read(ref _disposed) == 0
                            ? ActivitySamplingResult.AllData
                            : ActivitySamplingResult.None,
                    ActivityStarted = activity =>
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            startedWhileActive.AddOrUpdate(activity, s_activeActivityMarker);
                        }
                    },
                    ActivityStopped = activity =>
                    {
                        var wasStartedWhileActive = startedWhileActive.Remove(activity);
                        if (Volatile.Read(ref _disposed) != 0 && !wasStartedWhileActive)
                        {
                            return;
                        }

                        // Entry-level copy at the stop boundary (api-decision.md §4). Tag entries
                        // are copied into a fresh dictionary; duplicate keys collapse to the last
                        // value per key (the §4 preserve-or-collapse decision) and null-key entries
                        // are skipped (the §4 null-key decision: the runtime permits null keys, a
                        // dictionary key cannot be null, and one malformed entry must not abort the
                        // whole capture). Tag values remain shared references with the caller —
                        // value sharing is the recorded boundary.
                        var tags = CopyTagEntries(activity.TagObjects);

                        // Capture order: TraceId, then ParentId, then ParentSpanId (api-decision.md
                        // §4, the capture-order paragraph). The runtime fills its ID caches lazily
                        // and the getters are order-sensitive:
                        //  - TraceId first: for a hierarchical child of a W3C parent it populates
                        //    the trace-id cache from the parent (TrySetTraceIdFromParent). The
                        //    ParentId getter's synthesising branch reads that cache field directly,
                        //    so reading TraceId later would synthesise "00--{span}-00" (an empty
                        //    trace segment) when the caller pre-read ParentSpanId before Stop:
                        //    that populates the parent-span-id cache while the hierarchical
                        //    child's trace-id cache is still null.
                        //  - ParentId before ParentSpanId: reading ParentSpanId first caches the
                        //    parent span id from Parent.SpanId without the ambient parent's trace
                        //    flags, so the later ParentId read synthesises "-00" flags even when
                        //    the ambient parent's native Id ends "-01"; reading ParentId first
                        //    takes the ambient branch (_parentId = Parent.Id) and preserves the
                        //    match.
                        // SpanId and Id read the activity's own fields, generated at Start for a
                        // stopped activity — no parent-cache interaction and no order sensitivity
                        // (the §4 capture-order walk). Values the caller cached before capture are
                        // beyond the collector's control (the §4 capture-order boundaries).
                        var traceId = activity.TraceId;
                        var parentId = activity.ParentId;
                        var parentSpanId = activity.ParentSpanId;
                        var spanId = activity.SpanId;
                        // A stopped activity has always been started, and Start generates the
                        // native Id (the W3C Id getter synthesises it lazily), so Activity.Id is
                        // non-null at the stop boundary.
                        var id = activity.Id!;

                        // The event and link entries are copied into snapshot records whose tag
                        // entries are copied into the read-only snapshot dictionary (the §4
                        // element-type decision). The runtime structs are not stored: copying them
                        // shares their tag backing, whose enumerator exposes a writable reference —
                        // a write through a returned element or through the emitter's original
                        // struct reached the snapshot. Each record's tag values remain shared
                        // references (§4 value-sharing boundary). The snapshot wrappers implement
                        // only the read-only interfaces — no mutable interface, generic or
                        // non-generic, is reachable, so there is no SyncRoot or cast path to the
                        // backing storage (the §4 container-mutability decision; the BCL
                        // ReadOnlyDictionary/ReadOnlyCollection leaked their backing through
                        // non-generic ICollection.SyncRoot).
                        var spanEvents = new List<ActivityEventRecord>();
                        foreach (var spanEvent in activity.Events)
                        {
                            spanEvents.Add(new ActivityEventRecord(
                                spanEvent.Name,
                                spanEvent.Timestamp,
                                CopyTagEntries(spanEvent.Tags)));
                        }

                        var links = new List<ActivityLinkRecord>();
                        foreach (var link in activity.Links)
                        {
                            links.Add(new ActivityLinkRecord(link.Context, CopyTagEntries(link.Tags)));
                        }

                        var record = new ActivityRecord(
                            activity.Source.Name,
                            activity.OperationName,
                            activity.DisplayName,
                            activity.Kind,
                            activity.Status,
                            activity.StatusDescription,
                            activity.StartTimeUtc,
                            activity.Duration,
                            traceId,
                            activity.TraceStateString,
                            spanId,
                            parentSpanId,
                            parentId,
                            id,
                            tags,
                            CopyBaggage(activity),
                            new SnapshotList<ActivityEventRecord>(spanEvents),
                            new SnapshotList<ActivityLinkRecord>(links));

                        lock (_gate)
                        {
                            _activities.Add(record);
                            SignalChange();
                        }
                    }
                };

                ActivitySource.AddActivityListener(_listener);
            }

            // An activity-only collector avoids initialising the runtime's metrics machinery.
            if (meterNames.Count > 0)
            {
                _meterListener = new MeterListener
                {
                    InstrumentPublished = (instrument, listener) =>
                    {
                        // No per-instrument filter (api-decision.md §3): every instrument of a
                        // selected meter is enabled, the match being the frozen meter name.
                        // The enabling is subject to the publication-dispatch boundary: a throw
                        // from an earlier-started listener's InstrumentPublished aborts the
                        // dispatch before this callback runs, leaving the instrument registered
                        // with its meter but never enabled for this collector (uncaptured),
                        // with the throw propagating to the instrument-creating thread.
                        if (meterNames.Contains(instrument.Meter.Name))
                        {
                            listener.EnableMeasurementEvents(instrument);
                        }
                    }
                };

                // Register each supported numeric type so captured values retain their type.
                _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.SetMeasurementEventCallback<float>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.SetMeasurementEventCallback<short>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.SetMeasurementEventCallback<byte>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.SetMeasurementEventCallback<decimal>((instrument, value, tags, state) => RecordMeasurement(instrument, value, tags));
                _meterListener.Start();
            }
        }

        private static SnapshotDictionary<string, string?> CopyBaggage(Activity activity)
        {
            var copied = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var item in activity.Baggage)
            {
                // Local entries precede inherited entries with the same key.
                if (item.Key != null)
                {
                    copied.TryAdd(item.Key, item.Value);
                }
            }

            return new SnapshotDictionary<string, string?>(copied);
        }

        // Copies tag entries into the read-only snapshot dictionary, collapsing duplicate keys to
        // the last value per key and skipping null-key entries (the §4 decisions a and e). The
        // collapse is load-bearing for event tags: AddException's TagList path permits duplicate
        // keys (ActivityTagsCollection itself rejects them, but the TagList bypasses it). Null keys
        // are reachable through AddException's TagList, through AddTag (no key validation) and
        // through a defaulted slot written via the runtime's writable tag enumerator; a dictionary
        // key cannot be null, and skipping the entry keeps the rest of the snapshot instead of
        // aborting the whole capture. Tag values remain shared references. A null source (an
        // ActivityLink without tags) yields an empty dictionary. The same helper serves the
        // measurement tag span (M2-01): the record path passes the caller's span through
        // untouched, so its span/array overloads deliver duplicate and null keys alike.
        private static SnapshotDictionary<string, object?> CopyTagEntries(IEnumerable<KeyValuePair<string, object?>>? tags)
        {
            var copied = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (tags != null)
            {
                foreach (var tag in tags)
                {
                    CopyTagEntry(copied, tag);
                }
            }

            return new SnapshotDictionary<string, object?>(copied);
        }

        private static SnapshotDictionary<string, object?> CopyTagEntries(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copied = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                CopyTagEntry(copied, tag);
            }

            return new SnapshotDictionary<string, object?>(copied);
        }

        // The §4 decisions a and e per entry: skip the null-key entry (a dictionary key
        // cannot be null) and collapse duplicate keys to the last value per key (the indexer
        // replaces the existing value).
        private static void CopyTagEntry(Dictionary<string, object?> copied, KeyValuePair<string, object?> tag)
        {
            if (tag.Key is null)
            {
                return;
            }

            copied[tag.Key] = tag.Value;
        }

        private void RecordMeasurement(Instrument instrument, object value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            // Copy tag entries while the callback's span is valid. Keep instrument metadata
            // in the snapshot so it can be inspected independently of the instrument.
            var record = new MeasurementRecord(
                instrument.Meter.Name,
                instrument.Name,
                instrument.GetType(),
                instrument.Unit,
                instrument.Description,
                value,
                CopyTagEntries(tags));

            lock (_gate)
            {
                _measurements.Add(record);
                SignalChange();
            }
        }

        /// <summary>
        /// Creates a collector that captures activities and measurements from the sources and meters selected in <paramref name="configure"/>.
        /// </summary>
        /// <param name="configure">An action that selects the activity sources and meters to capture.</param>
        /// <returns>A collector capturing completed activities and raw measurements until disposed.</returns>
        /// <remarks>
        /// Selection is frozen when <paramref name="configure"/> returns: the selected names are
        /// copied, and later calls on the options instance have no effect on this collector's
        /// capture (api-decision.md §3).
        /// </remarks>
        public static TestTelemetryCollector Create(Action<TestTelemetryOptions> configure) => new(configure);

        /// <summary>
        /// The activities that completed while this collector was active. <see cref="Clear"/>
        /// discards the records returned here since the last reset.
        /// </summary>
        public IReadOnlyList<ActivityRecord> Activities
        {
            get
            {
                lock (_gate)
                {
                    return _activities.ToArray();
                }
            }
        }

        /// <summary>
        /// The raw measurements emitted by the selected meters while this collector was active.
        /// <see cref="Clear"/> discards the records returned here since the last reset.
        /// </summary>
        public IReadOnlyList<MeasurementRecord> Measurements
        {
            get
            {
                lock (_gate)
                {
                    return _measurements.ToArray();
                }
            }
        }

        /// <summary>
        /// Waits until the captured records satisfy a condition.
        /// </summary>
        /// <param name="condition">A quick, read-only check of the collector's snapshots.</param>
        /// <param name="timeout">The time budget across all checks. Use <see cref="TimeSpan.Zero"/>
        /// for a single immediate check.</param>
        /// <param name="cancellationToken">A token that can cancel the wait.</param>
        /// <remarks>
        /// Checks existing records immediately and rechecks after captures or <see cref="Clear"/>.
        /// Several changes can trigger a single check. Waiting never pulls observable instruments.
        /// Neither cancellation nor timeout can interrupt a running condition.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="condition"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The timeout is negative or the remaining
        /// wait exceeds the runtime timer limit of 4,294,967,294 milliseconds.</exception>
        /// <exception cref="TimeoutException">The condition was not met within the timeout.</exception>
        /// <exception cref="OperationCanceledException">The caller cancelled the wait.</exception>
        /// <exception cref="ObjectDisposedException">The collector was disposed while waiting or before the wait began.</exception>
        public async Task WaitUntilAsync(
            Func<TestTelemetryCollector, bool> condition, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(condition);
            ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
            var started = Stopwatch.GetTimestamp();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Subscribe before checking so a capture during the check cannot be missed.
                // Run user code outside the gate and off the listener's callback stack.
                Task changed;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed != 0, this);
                    _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    changed = _changed.Task;
                }

                if (condition(this))
                {
                    return;
                }

                var remaining = timeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException();
                }

                await changed.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
        }

        // Called under _gate. All current waiters share one notification.
        private void SignalChange()
        {
            _changed?.TrySetResult();
            _changed = null;
        }

        /// <summary>
        /// Discards the records captured so far while the listeners and the frozen selection stay
        /// active, so a test can drop setup captures between phases of one scenario
        /// (docs/design/api-decision.md §5, the clear bullet). Both the activity and the measurement
        /// buffers are reset together in a single critical section of the collector's gate: every
        /// in-flight append — an activity stop or a measurement — is ordered either before the reset,
        /// and its record is then discarded, or after it, and its record then survives in the fresh
        /// lists. The gate serialises the reset against each append but does not order them, so a
        /// callback in flight at the moment of the call is not a barrier: whether its record is
        /// cleared or survives is decided by which side of the reset its append wins the gate, and a
        /// read after this call sees only records whose append was ordered after the reset. Arrays
        /// returned by earlier reads are stable snapshots and are not changed (api-decision.md §4).
        /// Clearing a collector that captured nothing is a no-op, and a second clear is a no-op only
        /// while the buffers are still empty (no intervening appends). Clearing after
        /// <see cref="Dispose"/> discards the remaining captured records and throws nothing; it does
        /// not restart capture, which disposal stopped (subject to the §5 in-flight exceptions).
        /// </summary>
        public void Clear()
        {
            // One critical section resets both buffers, so every append on either signal is ordered
            // against the same reset point (api-decision.md §5, the clear bullet): the append wins
            // the gate before this section and its record is cleared, or it wins afterwards and it
            // survives in the fresh list. The listeners, the frozen selection and the record
            // capture-path state are untouched — only the captured lists are reset. Reads take the
            // per-read ToArray() copy (§4), so no previously returned array aliases the cleared
            // storage and existing snapshots are unaffected.
            lock (_gate)
            {
                _activities.Clear();
                _measurements.Clear();
                SignalChange();
            }
        }

        /// <summary>
        /// Pulls the current value of every enabled observable instrument of the selected meters:
        /// each pull re-invokes their MeasureFuncs, and each pulled value arrives as a fresh raw
        /// measurement readable through <see cref="Measurements"/> (api-decision.md §6). Reads
        /// never pull — <see cref="Measurements"/> returns only what has already been recorded
        /// and invokes no MeasureFunc. A pull with no meter selected, and a pull after
        /// <see cref="Dispose"/>, are no-ops. A MeasureFunc that throws does not stop the pull:
        /// the non-throwing instruments' measurements are still recorded, and the pull then
        /// throws the single <see cref="AggregateException"/> whose inner exceptions are the
        /// original per-instrument exceptions.
        /// </summary>
        public void PullObservableInstruments()
        {
            // The runtime delivers each value through the same callback as a recorded
            // measurement and aggregates exceptions from throwing observables after the walk.
            // The listener is absent when no meter was selected or disposal has removed it.
            Volatile.Read(ref _meterListener)?.RecordObservableInstruments();
        }

        /// <summary>
        /// Stops sampling and capturing new activities and measurements by marking the collector
        /// disposed and unregistering its listeners. Records already captured remain readable;
        /// disposal does not clear them. Disposing twice is a no-op. Callbacks already in flight
        /// for activities started while the collector was active — and in-flight measurement
        /// callbacks whose traversal reaches the collector — may still deliver a record after this
        /// returns (delivery-conditional, on both runtimes). Even when an
        /// <see cref="ActivitySource"/> construction races disposal on .NET 10 and retains a stale
        /// reference to the disposed <see cref="ActivityListener"/> (which .NET 11 sweeps off),
        /// this collector declines new attachments once disposal begins, returns
        /// <see cref="ActivitySamplingResult.None"/> for subsequent sampling callbacks, and skips
        /// capturing activities started after disposal on both runtimes (api-decision.md §5).
        /// </summary>
        public void Dispose()
        {
            // Publish disposal before detaching the activity listener so any racing
            // ShouldListenTo, Sample, SampleUsingParentId, ActivityStarted or ActivityStopped
            // callback sees the disposed state across threads.
            Interlocked.Exchange(ref _disposed, 1);
            lock (_gate)
            {
                SignalChange();
            }
            Interlocked.Exchange(ref _listener, null)?.Dispose();
            Interlocked.Exchange(ref _meterListener, null)?.Dispose();
        }
    }
}
