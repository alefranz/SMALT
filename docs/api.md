# SMALT API reference

**Status:** Reference for the public API of **SMALT** (_Spans and Metrics
Assertion Library for Testing_) — a .NET testing library for OpenTelemetry spans
and metrics (activities and metric measurements), companion to
[MELT](https://github.com/alefranz/MELT) for logging — against **`SMALT`
`0.1.0`**.
Assembly and root namespace **`SMALT`**; target framework **`net10.0`**; zero
package dependencies; MIT licence. See the [guide](guide.md) for usage examples,
the [agent reference](agents.md) for a compact summary and the
[design decisions](design/api-decision.md) for the rationale behind the API.

The package exports six types.

| Type | Role |
| --- | --- |
| [`TestTelemetryCollector`](#testtelemetrycollector) | the combined facade: creates the listeners, holds both captured signals |
| [`TestTelemetryOptions`](#testtelemetryoptions) | the selection configuration passed to `Create` |
| [`ActivityRecord`](#activityrecord) | a snapshot of a completed activity |
| [`ActivityEventRecord`](#activityeventrecord) | a snapshot of a span event on an `ActivityRecord` |
| [`ActivityLinkRecord`](#activitylinkrecord) | a snapshot of a link on an `ActivityRecord` |
| [`MeasurementRecord`](#measurementrecord) | a snapshot of a raw measurement |

All four record types are `sealed` with get-only properties and internal constructors:
no public or protected member exposes writable backing storage, and tag values are
intentionally shared references with the caller (§4 decision b).

## `TestTelemetryCollector`

```csharp
public sealed class TestTelemetryCollector : IDisposable
```

The combined collector: one object per test scenario, holding the captured
`Activities` and `Measurements` (§1: the combined facade is the settled setup style).

### `Create`

```csharp
public static TestTelemetryCollector Create(Action<TestTelemetryOptions> configure)
```

- Throws `ArgumentNullException` when `configure` is `null`.
- Runs `configure` against a fresh `TestTelemetryOptions` instance the caller may
  retain. **Selection is frozen when the configuration callback returns** (§3).
  The collector copies the selected activity-source and meter names
  into private ordinal `HashSet` snapshots that nothing exposes or mutates afterwards.
  Mutating the retained options after `Create` returns has no effect on this collector's
  capture — a late-added name neither brings a listener into existence nor matches a
  newly constructed source or meter (the regression tests are the four
  `tests/SMALT.Tests/SelectionFreezeTests.cs` facts).
- Each listener is created and registered only when at least one item of its signal is
  selected in the frozen snapshot (§1):
  - an `ActivityListener` only when at least one activity source is selected — with
    no selection there is no process-wide activity listener at all;
  - a `MeterListener` only when at least one meter is selected — so an activity-only
    collector starts no meter listener and does not force the static `System.Runtime`
    meter into existence (constructing a `MeterListener` forces it).
- The activity listener samples with `ActivitySamplingResult.AllData` for **both**
  `Sample` and `SampleUsingParentId` (§3): it requests full data (tags and events)
  without setting the `Recorded` flag, and `AllData` is mirrored for parent-id starts
  so a hierarchical parent-id start is not silently suppressed.
- There is no per-instrument filter (§3): every instrument of a selected meter is
  intended to be enabled — the match is the frozen meter name in the
  `InstrumentPublished` callback — and enabling requires the publication dispatch
  to reach the collector's `InstrumentPublished` callback AND the
  `EnableMeasurementEvents` call to succeed; a callback that returns normally is
  not proof of success. A throw from an earlier-started listener's
  `InstrumentPublished` aborts the live dispatch, which reaches the callbacks in
  order and stops at the first throw: the instrument is not enabled,
  **by that dispatch**, for the collectors whose `InstrumentPublished` the
  dispatch did not reach, and the throw propagates to the
  instrument-creating thread. The abort does not itself undo the subscriptions
  that dispatch had already installed, and it does not determine their later
  state — that depends on the runtime operations that actually ran; whether a
  later emission is delivered to an already-enabled collector is the §5 delivery
  condition, and a later-started collector's `Start` replay of a still-registered
  meter is a separate discovery path (§3). Pinned by
  `MeterSelectionTests.EarlierListenerThrowDuringPublication_LeavesInstrumentRegisteredButUncaptured_AndPropagatesToCreatingThread`
  (the skipped-callback half; its control counter shows a dispatch that reaches
  the collector's callback enabling and capturing normally in that test's
  configuration — the test is not proof that a reached callback always enables).

### `Activities` and `Measurements`

```csharp
public IReadOnlyList<ActivityRecord> Activities { get; }
public IReadOnlyList<MeasurementRecord> Measurements { get; }
```

- Each read returns a fresh `List<T>.ToArray()` copy taken under the collector's gate
  (§4/§5): a read is entirely before or entirely after each append — a partial record
  is never observed — and no array already returned is ever mutated, by later appends,
  by a `Clear` reset, or by disposal (§5, the snapshot-stability bullet;
  `CollectorConcurrencyTests.PreviouslyReturnedSnapshots_StableAcrossLaterAppendsAndDisposal`,
  `MeasurementConcurrencyTests.PreviouslyReturnedSnapshots_StableAcrossLaterAppendsAndDisposal`).
- When nothing has been captured yet, the read returns the shared empty array of that
  `List<T>` instantiation — a distinct array from `Array.Empty<T>()` (§4/§5).
- Within a **reset epoch** — the interval between consecutive `Clear` calls — every
  read is a consistent prefix of the eventual append order of that epoch, element-wise
  the same record references (§5, the read-atomicity and prefix-consistency bullets;
  `CollectorConcurrencyTests.ConcurrentReads_AreConsistentPrefixes_OfTheFinalAppendOrder`,
  `MeasurementConcurrencyTests.ConcurrentReads_AreConsistentPrefixes_OfTheFinalAppendOrder`).
- **Reads never pull** (§6): `Measurements` returns only what has already been
  recorded and invokes no MeasureFunc — a read never turns an inspection into an act
  (`ObservablePullTests.Reads_NeverInvokeMeasureFuncs_InspectionIsNotAnAct`).
- Activities become visible **at stop**; an unfinished activity is not captured (§4 —
  the snapshot moment is the `ActivityStopped` boundary; the collector has no other
  completion signal — pinned by `CollectorLifetimeTests.UnfinishedActivity_AtDisposal_IsNotCaptured`).
- Records remain readable after `Dispose` (disposal does not clear) and survive being
  discarded from a later read by a `Clear` reset (the arrays are copies).

### `Clear`

```csharp
public void Clear()
```

- Discards the records captured so far — both the activity and the measurement buffers,
  **together, in a single critical section** of the collector's gate — while the
  listeners and the frozen selection stay active, so a test can drop setup captures
  between phases of one scenario without re-registering anything (§5).
- The gate serialises the reset against each append but does not order them: an
  in-flight append ordered **before** the reset is cleared; one ordered **after** it
  survives in the fresh list. A read after `Clear` sees only records whose append was
  ordered after the reset (§5, the clear bullet — both orderings, for both signals,
  pinned by `tests/SMALT.Tests/CollectorResetTests.cs`:
  `ActivityAppendOrderedBeforeReset_IsCleared_WhileDispatchInFlight`,
  `ActivityAppendOrderedAfterReset_SurvivesInFreshLists`, and the two
  `MeasurementAppend…` mirrors).
- Arrays returned by earlier reads are stable snapshots and are unchanged by the reset
  (`CollectorResetTests.PreviouslyReturnedSnapshots_UnchangedAcrossClear`).
- Clearing a collector that captured nothing, and clearing twice in a row
  **with no intervening appends**, are no-ops: every `Clear()` is a reset
  point, not a callback barrier, and an append ordered between two clears is
  removed by the second — the no-op holds only while the buffers are still
  empty (§5, the clear bullet; the `Clear` XML doc).
- **After `Dispose`** it discards the remaining records, throws nothing, and does not
  restart capture — disposal is what stopped it
  (`CollectorResetTests.Clear_AfterDisposal_DiscardsCapturedRecords_WithoutThrowing`).

### `PullObservableInstruments`

```csharp
public void PullObservableInstruments()
```

See §6 of the design note for the rationale behind explicit pulls.

- Walks the **enabled** list of the selected meters (the
  runtime's own explicit collection — `RecordObservableInstruments` — the
  enabled instruments in first-enable order) and records the values actually
  delivered and appended. Each value actually delivered arrives as
  **one fresh raw `MeasurementRecord`** through the ordinary recording path — the
  **current** value with the instrument's identity (meter name, name, unit,
  description) and the copied tags — with **no accumulation, delta or deduplication**
  across pulls (`ObservablePullTests.SuccessivePulls_EachDeliversCurrentValueAsOneFreshMeasurement_NoAccumulationDeltaOrDedup`;
  a multi-value observable delivers one record per delivered value —
  `ObservablePullTests.MultiValueTaggedObservable_PullDeliversPerValueRecords_AndSharedSnapshotSemanticsHold`);
  a value-only `Func<T>` delivers an empty tag span when the pull reaches it. Neither
  selecting a meter nor calling the method guarantees a record: the instrument
  must be enabled (the §3 publication-dispatch boundary), the walk must reach it,
  and its MeasureFunc must deliver a value that the §5 delivery condition appends.
- **Reads never pull** (§6, above).
- **A pull with no selected meter or after disposal is a no-op.** Captured
  records remain readable (`ObservablePullTests.PullWithNoMeterSelected_IsNoOp_AndMeasureFuncNotInvoked`,
  `ObservablePullTests.PullAfterDisposal_IsNoOp_AndCapturedMeasurementsRemainReadable`).
  A pull racing disposal is subject to the §5 delivery-conditional qualification.
- **A MeasureFunc that throws does not stop the pull** (§6): the
  per-instrument catch permits the walk to resume at the next enabled node
  (MeterListener.cs:224-235), and the pull then throws the runtime's single
  `AggregateException` (no rewrap, no `Flatten`) whose inner exceptions are the
  **original** per-instrument exception instances; the non-throwing observables'
  measurements of that pull are recorded as the walk delivers them (the §5
  delivery condition applies to each) and readable when the caller catches the
  aggregate, provided no `Clear` is ordered between the append and the read —
  the named test pins the case without a reset — and a further pull performs its
  own walk of the enabled list, delivering to the callbacks it actually reaches
  (one throw does not poison the tick):
  `ObservablePullTests.ThrowingMeasureFunc_WalkContinues_AndPullThrowsAggregateWithOriginalInners`.
- Observable instruments of **unselected** meters are never enabled, are in no
  collection walk, and their MeasureFunc is never invoked
  (`ObservablePullTests.UnselectedMeterObservable_IsNotPulled_MeasureFuncNotInvoked`).

### `Dispose`

```csharp
public void Dispose()
```

- Unregisters the listeners — the `ActivityListener` is removed from the process-wide
  store and from each source's list, and the `MeterListener` is removed from the
  started list with its subscriptions (§5, the disposal bullet) — and capture stops.
  **Double disposal is a no-op** (`CollectorLifetimeTests.DoubleDispose_IsNoOp_AndRecordsRemainReadable`).
- **Records already captured remain readable**: disposal does not clear the lists
  (`CollectorLifetimeTests.Disposal_StopsNewCapture_ButKeepsCapturedRecords`).
- **In-flight delivery is delivery-conditional, on both runtimes** (§5, the disposal
  bullet): `Dispose` does not drain callbacks already in flight — the guarantee is
  about the observed listener snapshot, not real-time ordering. A stop dispatch already
  in flight at disposal for an activity started while the collector was active may
  still append its record after `Dispose` returns, provided the dispatch reaches the
  collector's callback and the callback completes
  (`CollectorConcurrencyTests.LateStop_AfterDisposal_StillAppends_WhenListenerInDispatchSnapshot`);
  a test must not assert that an in-flight callback cannot run after disposal.
- **Post-disposal sampling and capture stop on both .NET 10 and .NET 11, including
  under a construction-versus-disposal race** (§5, the disposal bullet; REL-01):
  at the raw runtime level, an `ActivitySource` whose construction races
  `ActivityListener.Dispose()` can still attach the disposed listener on .NET 10
  (where `ActivitySource` has no post-seed sweep, so `HasListeners()` can remain
  `true`), whereas .NET 11's constructor sweeps disposed listeners back off the
  racing source's list (`RegistrationRace_SourceConstructedDuringDisposal_DisposedListenerAttachmentIsVersionPinned`).
  SMALT's own `TestTelemetryCollector` guards its callbacks with a volatile disposal
  flag published before detaching the listener and tracks activities started while
  active weakly (`ConditionalWeakTable`), so on **both** .NET 10 and .NET 11:
  - `ShouldListenTo` returns `false` once disposal begins
    (`CollectorLifetimeTests.CollectorRace_SourceConstructedDuringDisposal_DisposedCollectorStopsSamplingAndCapturing`);
  - even when .NET 10 retains a stale listener reference after `ShouldListenTo` had
    already returned `true`, `Sample` and `SampleUsingParentId` return
    `ActivitySamplingResult.None` and `ActivityStopped` skips activities not started
    while active, so the disposed collector samples zero and captures zero new
    activities — and never upgrades another listener's sampling or grows its buffer
    (`CollectorLifetimeTests.CollectorRace_StaleDisposedListenerAttachedOnSource_StopsSamplingAndCapturingAfterDisposal`,
    `CollectorLifetimeTests.CollectorRace_StaleDisposedListenerWithAnotherActiveListener_DoesNotUpgradeSamplingOrCaptureAfterDisposal`).
  The sequential case — construction ordered *after* disposal completes — likewise
  captures nothing on either runtime.
- The measurement side carries its own delivery condition (§5). The record path
  walks the instrument's subscription list live and lock-free, so the condition is about the **link the
  walker observes**, not real-time ordering — a subscription is skipped when the
  traversal follows a link that bypasses it
  (`MeasurementConcurrencyTests.EmissionRacingDisposal_DispatchDoesNotReachCollector_WhenUnlinkedBeforeTraversal`),
  while an observable pull whose walk already holds the enabled-list node may still
  append after `Dispose` returns
  (`MeasurementConcurrencyTests.LatePull_AfterDisposal_StillAppends_WhenWalkHoldsEnabledNode`).

### Lifetime rules

- One collector per test scenario; the test creates it and holds it — the code under
  test never receives it (§1/§2: no SUT-consumed object, no hosted path, no second
  access path, hence no sink).
- The code under test creates its own ordinary `ActivitySource`/`Meter` and emits
  through them; the collector listens to those names process-wide (§1).
- Dispose at the end of the scenario (`using`). `Clear` is for resetting **within** a
  scenario; `Dispose` ends it (§5).

## `TestTelemetryOptions`

```csharp
public sealed class TestTelemetryOptions
```

Options for configuring which activity sources and meters are captured.

### Constructor

```csharp
public TestTelemetryOptions()
```

The public parameterless constructor — the type's only constructor. `Create`
invokes it to build the fresh instance the configuration action receives (the
`Create` section above); the constructor itself selects nothing, so a fresh
instance carries an empty selection until `ListenToActivitySource`/`ListenToMeter`
are called.

### `ListenToActivitySource`

```csharp
public TestTelemetryOptions ListenToActivitySource(string name)
```

Selects the activity source with the specified exact name for capture. Matching is
ordinal (a case-only mismatch does not match); several selections are unioned; there
is no prefix or namespace filter (§3). Throws `ArgumentException` when `name` is
`null` or whitespace. Returns the current instance for chaining.

### `ListenToMeter`

```csharp
public TestTelemetryOptions ListenToMeter(string name)
```

Selects the meter with the specified exact name for capture — every instrument of a
selected meter is intended to be enabled (§3, no per-instrument filter). Throws
`ArgumentException` when `name` is `null` or whitespace. Returns the current instance
for chaining.

The collector freezes the selected names when configuration completes (§3).
Calls on a retained instance after `Create` returns have no effect on that
collector's capture (`tests/SMALT.Tests/SelectionFreezeTests.cs`).

## `ActivityRecord`

```csharp
public sealed class ActivityRecord
```

A snapshot of an activity that completed (stopped) during capture (§4). The entries
are copied at the stop boundary; tag values remain shared references with the caller
(value-sharing boundary, §4 decision b).

| Property | Type | Contract |
| --- | --- | --- |
| `SourceName` | `string` | the name of the `ActivitySource` the activity was emitted from |
| `OperationName` | `string` | the operation name the activity was started with |
| `DisplayName` | `string` | the display name at stop time; defaults to the operation name when not set |
| `Kind` | `ActivityKind` | the kind of the activity |
| `Status` | `ActivityStatusCode` | the status code set on the activity at stop time |
| `StatusDescription` | `string?` | the status description at stop time, or `null` when none was set |
| `StartTimeUtc` | `DateTime` | the UTC start time of the activity |
| `Duration` | `TimeSpan` | end time minus start time, as recorded at stop |
| `TraceId` | `ActivityTraceId` | the trace identifier of the activity (captured first — see below) |
| `SpanId` | `ActivitySpanId` | the span identifier of the activity |
| `ParentSpanId` | `ActivitySpanId` | the parent span id as supplied by the runtime at stop, or the default value when the runtime has no W3C parent span id to supply (see `ParentId`) |
| `ParentId` | `string?` | the parent ID string (`Activity.ParentId`) supplied by the runtime at stop, or `null` when the runtime has no parent supply (see below) |
| `Id` | `string` | the activity's native ID (`Activity.Id`) captured at stop — the W3C ID (`00-{traceId}-{spanId}-{flags}`) for a W3C activity, or the hierarchical ID for a hierarchical activity; captured so parent/child snapshots can be matched ([§4](design/api-decision.md#4-snapshot-ownership)) |
| `Tags` | `IReadOnlyDictionary<string, object?>` | the tags set on the activity, copied at stop time (snapshot semantics below) |
| `SpanEvents` | `IReadOnlyList<ActivityEventRecord>` | the span events added to the activity, copied at stop time (§4 decision d) |
| `Links` | `IReadOnlyList<ActivityLinkRecord>` | the links added to the activity, copied at stop time (§4 decision d) |

Full field fidelity is pinned by `ActivitySnapshotTests.CompletedActivity_SnapshotPreservesAllFields`.

**`Id`, `ParentId`, `ParentSpanId` — runtime-supplied identifiers.** The collector
captures the identifiers as the runtime supplies them at stop, **without repairing
caller-cached values** — it does not re-synthesise or normalise them: the
`Id`/`ParentId` strings are the runtime's own verbatim strings. The capture
order is `TraceId`, then `ParentId`, then `ParentSpanId`.

In ordinary ambient starts under a live W3C parent, the child's `TraceId` matches
the parent's `TraceId` and the child's `ParentSpanId` matches the parent's
`SpanId`. This holds on .NET 10 and .NET 11 without an explicit context or
parent-id string and without reading the child's identifiers before stop.
Other configurations depend on the runtime. A W3C child behind an intervening
hierarchical parent can carry a fresh
`TraceId`. An explicit context with a default span ID can supply the trace ID
even when the runtime attaches a W3C ambient parent. Native-string equality
`child.ParentId == parent.Id` depends on the parent's format, the start
configuration, the pre-read order and the runtime — the `Id`/`ParentId`
strings are the runtime's own supply, captured verbatim, with no general
equality or inequality rule. See the [snapshot decisions](design/api-decision.md#4-snapshot-ownership)
for the portability boundary.

Check the `Recorded` bit **independently of the other trace flags** — never the full flag
byte, which the runtime stamps differently across versions (`.NET 10` and
`.NET 11` differ only in the `RandomTraceId` bit of runtime-generated W3C root
ids). The ambient match (no pre-read) is pinned by
`ActivitySnapshotTests.RecordedAmbientParent_ChildSnapshotParentId_MatchesParentNativeId`;
the pre-read synthesis contrast by
`ActivitySnapshotTests.MixedFormatChildOfW3CParent_TraceSegmentPreserved_InAllPreReadModes`;
the hierarchical nested case by
`ActivitySnapshotTests.HierarchicalNestedActivities_AcrossAwait_MatchParentIdToCapturedNativeId`.

## `ActivityEventRecord`

```csharp
public sealed class ActivityEventRecord
```

A snapshot of a span event on an `ActivityRecord`, copied at the stop boundary (§4
decision d: SMALT's own snapshot record type — the runtime's `ActivityEvent` struct is
**not** stored, because its copies share a tag backing whose enumerator exposes a
writable reference, so a write through a returned element or through the emitter's
original struct would reach the snapshot).

| Property | Type | Contract |
| --- | --- | --- |
| `Name` | `string` | the event name. Inherited runtime boundary: a defaulted event (`AddEvent(default)`) bypasses the `ActivityEvent` constructor's normalisation, so `Name` — declared non-nullable — can hold `null` for a defaulted event (pinned by `ActivitySnapshotTests.DefaultActivityEvent_InheritedNullName_PreservedAsSupplied`) |
| `Timestamp` | `DateTimeOffset` | the event timestamp as supplied (the default timestamp for a defaulted event) |
| `Tags` | `IReadOnlyDictionary<string, object?>` | the event's tag entries, copied into a read-only dictionary at the stop boundary (snapshot semantics below) |

Isolation against both mutation paths is pinned by
`ActivitySnapshotTests.NestedTagEntries_OriginalEmittedStructs_CannotRewriteSnapshot`
(emitter path) and `ActivitySnapshotTests.NestedTagEntries_SnapshotElements_ExposeNoWritableTagPath`
(consumer path).

## `ActivityLinkRecord`

```csharp
public sealed class ActivityLinkRecord
```

A snapshot of a link on an `ActivityRecord`, copied at the stop boundary (§4 decision d,
as for `ActivityEventRecord`).

| Property | Type | Contract |
| --- | --- | --- |
| `Context` | `ActivityContext` | the link's context, as supplied |
| `Tags` | `IReadOnlyDictionary<string, object?>` | the link's tag entries, copied into a read-only dictionary at the stop boundary; a link without tags exposes an **empty** dictionary rather than the runtime's `null` |

## `MeasurementRecord`

```csharp
public sealed class MeasurementRecord
```

A snapshot of a raw measurement emitted by an instrument of a selected meter, copied
at the emission callback (§4). The snapshot owns the copied metadata and
retains no live instrument reference.

| Property | Type | Contract |
| --- | --- | --- |
| `MeterName` | `string` | the name of the emitting `Meter` (copied at emission) |
| `InstrumentName` | `string` | the name of the emitting instrument (copied at emission) |
| `Unit` | `string?` | the instrument's unit, copied at emission |
| `Description` | `string?` | the instrument's description, copied at emission |
| `Value` | `object` | the raw value **in its original numeric type** — `byte`, `short`, `int`, `long`, `float`, `double` or `decimal` (the dispatch boxes, it does not convert); the record holds the delivered measurement itself, **not** an SDK aggregate — no sum, count or bucketing is computed — so each delivered repeated recording appears as its own record (histogram bucket boundaries are advice only — `HistogramTest.RepeatedHistogramRecordingsAreEachObservedIndividuallyAsRawValues`, `MeasurementSnapshotTests.SupportedNumericTypes_ArriveWithTheirOriginalType`) |
| `Tags` | `IReadOnlyDictionary<string, object?>` | the measurement's tags, copied at emission (snapshot semantics below) |

## Snapshot semantics (both signals)

The §4 decisions apply to the activity and measurement tag surfaces alike (shared
copy helper):

- **Entries are copied at the snapshot moment; values are shared.** The snapshot
  copies the tag key/value structs, the event and link list elements and the record
  objects at the snapshot moment (the `ActivityStopped` boundary for activities, the
  emission callback for measurements) and leaves the **value objects shared** with the
  caller — a mutable tag value mutated after the snapshot moment is still visible
  through the captured record. That sharing is the documented boundary, not an
  oversight (decision b; `ActivitySnapshotTests.MutableTagValues_RemainShared_DocumentedBoundary`,
  `MeasurementSnapshotTests.MutableTagValues_RemainShared_DocumentedBoundary`).
  Structural changes to the source activity after stop cannot rewrite the snapshot
  (`ActivitySnapshotTests.PostStopChanges_DoNotRewriteSnapshot`).
- **Duplicate keys collapse to the last value per key** (decision a): the runtime
  permits the same key twice; the snapshot keeps only the last one. The collapse is
  load-bearing for event tags (`AddException`'s `TagList` path delivers duplicates —
  `ActivitySnapshotTests.AddExceptionDuplicateTagKeys_CollapseToLastValue`).
  `ActivitySnapshotTests.DuplicateTagKeys_CollapseToLastValue`,
  `MeasurementSnapshotTests.DuplicateTagKeys_CollapseToLastValue`.
- **Null-key entries are skipped** (decision e): a dictionary key cannot be null, so
  one malformed entry cannot abort the capture; empty-string keys are kept.
  `ActivitySnapshotTests.NullKeyActivityTags_Skipped_EmptyKeyPreserved` (and the three
  `NullKey…DoesNotAbortCapture` tests), `MeasurementSnapshotTests.NullKeyTagEntry_IsSkipped_AndMeasurementKept`.
- **The collection surfaces are non-castable and read-only** (decision c): `Tags`,
  `SpanEvents` and `Links` implement only the read-only collection interfaces — no
  mutable interface, generic or non-generic, is implemented, so there is no
  `SyncRoot` and no cast path to the backing storage.
  `ActivitySnapshotTests.SnapshotContainers_AreReadOnlyAndNotCastable`,
  `ActivitySnapshotTests.SnapshotBackingStorage_NotMutableThroughSyncRootOrInterfaceCasts`,
  `MeasurementSnapshotTests.MeasurementTags_AreReadOnlyAndNotCastable`.

## Common failure cases

Every case below is pinned by the named canonical test(s) or the named section of the
design note — no speculative behaviour is promised.

### Missing captures

- **The source or meter is not selected, or the name does not match exactly.**
  Selection is by exact ordinal name; a case-only mismatch does not match, and an
  unselected third name is excluded even when it shares an instrument name with a
  selected meter. Evidence:
  `CollectorLifetimeTests.TwoSelectedSourcesAreCaptured_AndUnrelatedThirdIsExcluded`,
  `CollectorLifetimeTests.NoActivitySourcesSelected_CapturesNoActivities`,
  `MeterSelectionTests.UnrelatedMeter_IsExcluded_WhenInstrumentNameIsShared`,
  `MeterSelectionTests.NoMetersSelected_CapturesNoMeasurements`; design note §3.
- **An unfinished activity is never captured.** There is no stop-driven snapshot
  moment until the activity stops; disposal does not force completion. Evidence:
  `CollectorLifetimeTests.UnfinishedActivity_AtDisposal_IsNotCaptured`; design note §4.
- **An instrument of a selected meter is not enabled, by the aborted dispatch,
  for the collectors whose `InstrumentPublished` that dispatch did not reach**
  when the live publication dispatch was aborted by an earlier-started
  listener's `InstrumentPublished` throw — the throw propagates to the
  instrument-creating thread, and the dispatch reaches the started listeners'
  callbacks in order and stops at the first throw. A reached callback is not
  proof of enabling: `EnableMeasurementEvents` must succeed (it silently
  declines a disposed meter or listener), and the abort does not itself undo
  the subscriptions that dispatch had already installed — whether a later
  emission is delivered to any collector is the §5 delivery condition, not a
  consequence of the abort. This finding scopes the aborted dispatch, not the
  instrument's whole life: a later-started collector whose `Start` replay walks
  a still-registered meter can still reach it (enabling then subject to the
  same conditions). Evidence:
  `MeterSelectionTests.EarlierListenerThrowDuringPublication_LeavesInstrumentRegisteredButUncaptured_AndPropagatesToCreatingThread`
  (the skipped-callback half; it does not prove a reached callback always
  enables);
  design note §3 (the publication-dispatch boundary), §5 (the delivery
  condition).
- **The `Recorded` bit is absent (or present) — it is not the collector's.** The
  collector samples with `AllData`, which requests full data **without setting
  `Recorded`**, and never marks an activity as recorded on its own; a stopped
  activity's `Recorded` additionally reflects any other sampler's result, the caller,
  and the parent. Assert the bit independently of the other trace flags — never the
  full flag byte. Evidence:
  `CollectorLifetimeTests.AllData_NoAmbientParent_RecordedFalse_AndFlagsUnchanged`;
  design note §3 (sampling) and §4 (captured flags).
- **A disposed collector stops sampling and capturing new activities on both
  runtimes.** After `Dispose()` returns, a disposed `TestTelemetryCollector` stops
  sampling (`Sample` and `SampleUsingParentId` return `None`) and stops capturing new
  activities on both .NET 10 and .NET 11 — whether a source is constructed
  sequentially after disposal or mid-construction racing disposal (on .NET 10 the
  runtime itself may retain a stale `ActivityListener` attachment on a racing source
  so `source.HasListeners()` can still be `true`, whereas .NET 11 sweeps it off, but
  SMALT's disposed collector still samples and captures nothing from it). Only an
  in-flight stop dispatch for an activity started while the collector was active may
  still append after `Dispose()` returns (delivery-conditional, §5). Evidence:
  `CollectorLifetimeTests.CollectorRace_SourceConstructedDuringDisposal_DisposedCollectorStopsSamplingAndCapturing`,
  `CollectorLifetimeTests.CollectorRace_StaleDisposedListenerAttachedOnSource_StopsSamplingAndCapturingAfterDisposal`,
  `CollectorLifetimeTests.CollectorRace_StaleDisposedListenerWithAnotherActiveListener_DoesNotUpgradeSamplingOrCaptureAfterDisposal`,
  `CollectorLifetimeTests.RegistrationRace_SourceConstructedDuringDisposal_DisposedListenerAttachmentIsVersionPinned`;
  design note §5 (the disposal bullet and REL-01 update).

### Late registration

- **Adding a name after `Create` returns has no effect.** The selection is frozen at
  configuration completion: a late-added name neither brings a listener into existence
  nor matches a newly constructed source or meter, and the original selection is
  preserved. The options instance stays mutable (the add methods still record the name
  and return the instance for chaining) — the freeze is the collector's read boundary,
  not a mutation ban. Evidence: all four `tests/SMALT.Tests/SelectionFreezeTests.cs`
  facts; design note §3 (selection).
- **An `ActivitySource` created before the collector.** Later emissions are captured
  (the later-registered listener is discovered for subsequent starts); emissions that
  happened before the collector existed are **not replayed** — an emission before any
  matching listener exists returns `null` and is not buffered. Evidence:
  `CollectorLifetimeTests.CollectorCreatedBeforeSource_CapturesFirstEmission`,
  `CollectorLifetimeTests.CollectorCreatedAfterSource_CapturesLaterEmission_AndDoesNotReplayEarlierEmission`.
- **A `Meter`'s instruments created before the collector — the `Start` replay path.**
  A late-started `MeterListener` discovers, at its own `Start`, the instruments
  already published on meters still registered at that moment: for each
  instrument it reaches, the replay invokes the starting collector's own
  `InstrumentPublished` callback — an earlier raw listener is not called as part
  of that collector's replay —
  and capture requires the callback to be reached AND the
  `EnableMeasurementEvents` call to succeed. Capture is decided per emission by
  the record path's walk: a measurement is captured when the walk encounters the
  collector's subscription and its callback completes (the §5 delivery
  condition) — the walk is the boundary, not the replay's completion, so an
  emission that began before the replay finished (or before a concurrent enable
  ran) is captured when its walk reaches the subscription — and an emission
  whose walk completed without encountering the subscription is not replayed
  afterwards (the replay is discovery of already-published instruments, not a
  redelivery of measurements). **Instruments created after
  the collector instead go through the live publication dispatch** — the §3
  publication-dispatch boundary: a throw from an earlier-started listener's
  `InstrumentPublished` can skip the collector's callback for such an instrument
  (the missing-capture case above). The named test is a single-collector example
  (no other SMALT collector is involved). Evidence:
  `MeterSelectionTests.InstrumentsCreatedBeforeAndAfterCollector_AreBothCaptured`;
  design note §3 (registration and selection).
- **A source whose construction races the collector's disposal.** SMALT stops
  sampling and stops capturing new activities on **both** .NET 10 and .NET 11 even in
  the mid-construction race window (returning `false` from `ShouldListenTo` once
  disposal begins, returning `None` from `Sample`/`SampleUsingParentId`, and skipping
  post-disposal stops in `ActivityStopped`). Only the underlying runtime's
  `ActivitySource.HasListeners()` observation when `Dispose()` runs between
  `ShouldListenTo` returning `true` and `AddListener` remains version-pinned
  (`true` on .NET 10, `false` on .NET 11). Evidence: the collector-level and raw
  race tests in `CollectorLifetimeTests.cs`; design note §5.

### Observable callbacks

- **Nothing arrives until the test pulls.** Observable instruments of a selected
  meter are intended to be enabled like every other instrument (the §3
  publication-dispatch boundary decides which of them are), and the pull walks
  the **enabled** list of the selected meters, but **nothing is delivered until
  the test calls `PullObservableInstruments()`** — forgetting the pull leaves no
  observable
  records for this collector in `Measurements`, even though the MeasureFuncs
  exist (records of the meter's basic instruments, if any, are unaffected; the
  guide's observable example — observables only — asserts
  `Assert.Empty(telemetry.Measurements)` before the first pull). Evidence: design note
  §6 and the observable-instruments section of the [guide](guide.md#observable-instruments).
- **Reads never pull.** `Measurements` returns only what has already been recorded;
  inspection does not invoke the code under test's MeasureFuncs. Evidence:
  `ObservablePullTests.Reads_NeverInvokeMeasureFuncs_InspectionIsNotAnAct`; design note §6.
- **A MeasureFunc that throws.** The per-instrument catch permits the walk to
  resume at the next enabled node (MeterListener.cs:224-235), and the pull then
  throws the runtime's single `AggregateException` whose inner exceptions are the
  original per-instrument exceptions (asserted by identity); the non-throwing
  observables' measurements of that pull are recorded as the walk delivers them
  (the §5 delivery condition applies to each) and readable when the caller
  catches the aggregate, provided no `Clear` is ordered between the append and
  the read — the named test pins the case without a reset — and a further pull
  performs its own walk of the enabled list, delivering to the callbacks it
  actually reaches.
  Evidence: `ObservablePullTests.ThrowingMeasureFunc_WalkContinues_AndPullThrowsAggregateWithOriginalInners`;
  design note §6 (probe 12).
- **Pulling after `Dispose`, or with no meter selected, is a no-op.** No throw, no
  delivery; captured records remain readable. Evidence:
  `ObservablePullTests.PullAfterDisposal_IsNoOp_AndCapturedMeasurementsRemainReadable`,
  `ObservablePullTests.PullWithNoMeterSelected_IsNoOp_AndMeasureFuncNotInvoked`; design note §6.
- **Each pull is fresh, not cumulative.** No accumulation, delta or deduplication
  across pulls: a further pull performs its own walk of the enabled list, and
  each value it actually delivers and appends arrives as a fresh raw
  `MeasurementRecord`. In metric spike probe 11
  (`ObservableCounter_TwoExplicitCollections_EachDeliversCurrentValueAsFreshMeasurement`),
  at the checkpoint after the first explicit collection the callback had
  delivered exactly one measurement, value `10`, and at the checkpoint after
  the second it had delivered exactly two — the sequence `[10, 20]`, one
  fresh measurement per (collection, instrument).
  Evidence:
  `ObservablePullTests.SuccessivePulls_EachDeliversCurrentValueAsOneFreshMeasurement_NoAccumulationDeltaOrDedup`;
  design note §6 (probe 11).

### Classic pitfalls pinned by the canonical tests

- **The `Recorded` bit is not collector-set** — covered in the missing-capture cases
  above; the portable form of the assertion (check the bit independently of the other
  trace flags) is described in §4 of the design note.
- **Tag values are shared references, not deep copies.** A mutable tag value mutated
  after the snapshot moment is still visible through the record on the activity,
  event, link and measurement tag surfaces alike — the documented boundary (design
  note §4 decision b; `ActivitySnapshotTests.MutableTagValues_RemainShared_DocumentedBoundary`,
  `MeasurementSnapshotTests.MutableTagValues_RemainShared_DocumentedBoundary`).
- **Snapshots are stable.** An array returned by an earlier read is never mutated by
  later appends, by a `Clear` reset, or by disposal; within a reset epoch every read
  is a consistent prefix of the eventual append order. Evidence:
  `CollectorConcurrencyTests.PreviouslyReturnedSnapshots_StableAcrossLaterAppendsAndDisposal`,
  `MeasurementConcurrencyTests.PreviouslyReturnedSnapshots_StableAcrossLaterAppendsAndDisposal`,
  `CollectorResetTests.PreviouslyReturnedSnapshots_UnchangedAcrossClear`; design note §5.
- **The tag surfaces cannot be mutated through a cast.** No mutable interface
  (generic or non-generic) is reachable, and there is no `SyncRoot` leak to the
  backing storage. Evidence: `ActivitySnapshotTests.SnapshotContainers_AreReadOnlyAndNotCastable`,
  `ActivitySnapshotTests.SnapshotBackingStorage_NotMutableThroughSyncRootOrInterfaceCasts`,
  `MeasurementSnapshotTests.MeasurementTags_AreReadOnlyAndNotCastable`; design note §4 decision c.
- **Parallel tests must use distinct names.** Listeners are registered process-wide by
  name, and a collector can receive only its selected names' emissions — a one-way
  exclusion: distinct names prevent cross-capture (they do not insulate a meter's
  live publication dispatch from process-wide listener failures — §3). Two
  collectors selecting the same name: for activities, each append requires the
  dispatch to reach that collector's callback and the callback to complete; for
  measurements, the instrument must have been enabled for each collector (the §3
  enabling conditions) and, for each emission, the record-path traversal must reach
  that collector's callback and it must complete (§5). A dispatch reaches the
  listeners' callbacks in order and stops at the first throw — including a throw
  from a raw listener the test registered, not only a SMALT collector's callback —
  so a later collector's callback never runs for that emission, while the abort
  itself undoes no append — subsequent buffer state depends on the operations
  that actually ran (for example a `Clear()` performed by a callback during that
  dispatch), and it says nothing about whether a later emission is delivered — a
  shared name is for deliberate interference tests, nothing else. Evidence:
  `CollectorConcurrencyTests.ParallelCollectors_DistinctSourceNames_DoNotInterfere`,
  `CollectorConcurrencyTests.SharedSourceName_TwoCollectors_BothCaptureEveryEmission`,
  `MeasurementConcurrencyTests.ParallelCollectors_DistinctMeterNames_DoNotInterfere`,
  `MeasurementConcurrencyTests.SharedMeterName_TwoCollectors_BothCaptureEveryEmission`;
  design note §5 (the isolation bullets).
