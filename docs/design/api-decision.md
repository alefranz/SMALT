# API decisions

See the [API reference](../api.md) for member contracts and the [guide](../guide.md)
for examples.

## 1. The combined collector

Use one disposable `TestTelemetryCollector` per scenario. Configure activities,
metrics or both through `Create`. One collector gives a test one lifetime and one
place to inspect related telemetry.

Create a runtime listener only for a signal with a selected name. An
activity-only test can run without initialising the runtime's metrics machinery.

## 2. Direct access to captured records

Expose `Activities` and `Measurements` on the collector so tests can use their
usual assertions. Application code emits through the .NET sources and meters
it already uses.

## 3. Selection and sampling

- Match source and meter names using ordinal equality. Copy the selected names
  when the configuration callback returns so each collector keeps its own set.
- Use `AllData` in both activity sampling callbacks. This requests the details
  needed for assertions without asking the runtime to set `Recorded`.
  `SampleUsingParentId` also covers hierarchical parent-id starts.
- Attempt to enable every instrument of a selected meter when the runtime
  announces it. The callback must be reached and enabling must succeed.
  An earlier listener can throw during publication and prevent SMALT from
  enabling that instrument. A later collector may discover an instrument the
  runtime still has registered. Registration can discover existing sources and
  instruments, but past emissions are never replayed.

## 4. Snapshot ownership

Copy activity data in the stop callback and measurement data in the
measurement callback. When the stop callback appends a record, it is visible
before `Stop()` returns, unless cleared. Measurements retain their original
numeric type and instrument metadata for assertions on raw values.
Capture the concrete type with `instrument.GetType()` so tests can distinguish
instruments that emit values of the same type without retaining the instrument.

Read `Activity.TraceStateString` at stop and copy the visible baggage separately
from tags. Keep the first entry for each ordinal baggage key because local
entries precede inherited ones. Later changes to the activity or its parent
leave the snapshot intact.

- **a.** Duplicate tag keys keep their last value.
- **b.** Tag entries are copied and their values are shared. Arbitrary tag objects
   cannot be deep-copied reliably.
- **c.** Record collections expose read-only interfaces and keep their backing
   storage private, including through interface casts.
- **d.** Events and links have dedicated snapshot records with copied tag entries.
   Storing the runtime structs would retain their original tag collections.
- **e.** Skip null keys, retain empty-string keys and keep the rest of the record.

Read activity identifiers in the order `TraceId`, `ParentId`, `ParentSpanId`.
Preserve the values the runtime supplies, including its native ID strings.
Identifier getters can populate runtime caches. Prior reads, explicit contexts
and parent-id strings can therefore affect the captured values.

Assert on typed `TraceId` and `ParentSpanId`/`SpanId` for ordinary nested
starts under a live W3C parent, without an explicit parent or identifier
pre-read. For other starts, the [activity snapshot tests](../../tests/SMALT.Tests/ActivitySnapshotTests.cs)
record runtime observations. The live activity's `Recorded` bit and the flags
in `ParentId` can differ. .NET 11 sets `RandomTraceId` (`0x02`) on W3C roots
with runtime-generated trace IDs. Assert on the flag your application depends
on, such as `Recorded` (`0x01`). [Example assertion](../testing-patterns.md#check-sampling-and-trace-flags)

## 5. Reads, reset and disposal

- Reads return stable copies of the buffers. Appends, reads and `Clear()` share
  a gate so a reader sees complete records. Ordering between concurrent
  emissions is the order in which their appends acquire the gate.
- `WaitUntilAsync` subscribes to changes under the same gate before evaluating
  the condition outside it. A capture during the check can therefore wake the
  waiter. Several changes can lead to one recheck, so wait for a condition
  that stays true until the test acts on it. Appends and resets wake all
  current waiters. Disposal wakes them to observe disposal. Waiting leaves
  observable callbacks idle. [Wait tests](../../tests/SMALT.Tests/CollectorWaitTests.cs)
- `Clear()` atomically empties both buffers while leaving selection and
  listeners active. An append ordered before the reset is cleared and one
  ordered after it survives. Previously returned snapshots remain usable.
  Clearing after disposal also discards the captured records.
- Dispose releases the listeners and leaves records readable. Activity callbacks
  must guard against a stale runtime attachment after disposal. Only a stop
  for an activity tracked while the collector was active can append after
  disposal, and only if its callback is delivered and completes.
- Activity stop dispatch uses a listener snapshot. Measurement dispatch walks
  live subscriptions. A racing measurement or observable pull can append
  after disposal if dispatch still reaches the collector and its callback
  completes. Disposal does not wait for in-flight callbacks.
- Names are process-wide. Give unrelated tests distinct names. Collectors
  selecting the same name can observe the same emission.

Use the [packed-consumer tests](../../ci/packed-consumer/ConsumerContractTests.cs)
for portable assertions. Core tests marked `RuntimeScope=VersionPinned` cover
runtime details such as the full activity flag byte and whether a stale
`ActivityListener` remains attached during a disposal race.

## 6. Observable instruments

Pull explicitly through `PullObservableInstruments()`. Property reads inspect
the buffers without invoking application callbacks. Each pull appends one
record per delivered value, without aggregation or deduplication. Pulling with
no meter selected or after disposal is a no-op.

Keep the runtime's error behaviour. A throwing observable does not stop the
walk. The pull throws one `AggregateException` containing the original
exceptions after the walk finishes. Values already delivered remain available
unless cleared. See the [observable pull tests](../../tests/SMALT.Tests/ObservablePullTests.cs).
