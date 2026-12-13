# API reference

All six types are in the `SMALT` namespace. For a first test, see [Getting started](guide.md).

The [unreleased build](release-notes.md#unreleased) adds `WaitUntilAsync`, `ActivityRecord.TraceState`, `ActivityRecord.Baggage` and `MeasurementRecord.InstrumentType`. These members are unavailable in the published 0.1.0 package.

## TestTelemetryCollector

Create one disposable collector directly in the test. It listens for activities, metrics or both independently of the application's dependency injection container.

| Member | Behaviour |
| --- | --- |
| `static TestTelemetryCollector Create(Action<TestTelemetryOptions> configure)` | Runs the configuration callback and starts listening for the selected names. Throws `ArgumentNullException` if `configure` is null. An empty selection captures nothing. |
| `IReadOnlyList<ActivityRecord> Activities` | The activities captured at stop, in the order the collector added them. |
| `IReadOnlyList<MeasurementRecord> Measurements` | The raw measurements captured, in the order the collector added them. Reading this property never runs observable callbacks. |
| `Task WaitUntilAsync(Func<TestTelemetryCollector, bool> condition, TimeSpan timeout, CancellationToken cancellationToken = default)` | Checks existing records immediately and rechecks after captures or resets. Throws `TimeoutException` on expiry, `OperationCanceledException` on cancellation or `ObjectDisposedException` on disposal. Waiting never pulls observable instruments. |
| `void PullObservableInstruments()` | Runs the enabled observable callbacks and appends one record per value delivered. Does nothing after disposal or when no meter is selected. After trying all enabled observables, throws an `AggregateException` containing any original callback exceptions. Records delivered during the pull remain available until cleared. |
| `void Clear()` | Empties both buffers together. The selection and listener registrations stay in place. After disposal, it still clears the buffers. |
| `void Dispose()` | Releases the listeners. Existing records remain readable. An activity stop, measurement or observable pull already in flight may still deliver a record. Repeated calls are safe. |

Pass a short, read-only condition to [`WaitUntilAsync`](guide.md#wait-for-background-work). A zero timeout checks once. Changes share one timeout budget, and the wait cannot interrupt a running condition. A null condition throws `ArgumentNullException`. Negative timeouts and remaining waits beyond the runtime timer limit (4,294,967,294 ms) throw `ArgumentOutOfRangeException`.

Each read of `Activities` or `Measurements` returns a snapshot of that buffer. A later append or reset leaves earlier snapshots intact. If an append races with `Clear()`, the record is discarded or kept according to whether it was added before or after the reset. Wait for work to finish if the test needs a stable boundary between phases. [See the lifetime decisions.](design/api-decision.md#5-reads-reset-and-disposal)

## TestTelemetryOptions

Use these methods inside the callback passed to `Create`. Each method returns the same options instance for chaining.

| Member | Behaviour |
| --- | --- |
| `TestTelemetryOptions ListenToActivitySource(string name)` | Adds an exact `ActivitySource.Name` to the selection. |
| `TestTelemetryOptions ListenToMeter(string name)` | Adds an exact `Meter.Name` to the selection. The collector subscribes to instruments published by that meter. |

Names are matched using ordinal equality. Prefixes and characters such as `*` are treated literally. Selecting a meter subscribes to its instruments. To check a particular instrument, filter `Measurements` by `InstrumentName`.

Both methods throw `ArgumentException` for a null, empty or whitespace-only name. Duplicate names are treated as one selection. The collector copies the selections when the callback returns. It can discover existing sources and instruments and captures future emissions.

## ActivityRecord

A snapshot of an activity taken when it stops. SMALT requests `ActivitySamplingResult.AllData` for selected sources so that tags and events can be collected without setting the `Recorded` bit. [See the sampling examples and runtime differences.](testing-patterns.md#check-sampling-and-trace-flags)

| Property | Type | Meaning |
| --- | --- | --- |
| `SourceName` | `string` | Name of the `ActivitySource`. |
| `OperationName` | `string` | Name passed when starting the activity. |
| `DisplayName` | `string` | Display name at stop. |
| `Kind` | `ActivityKind` | Role of the span, such as `Client` or `Server`. |
| `Status` | `ActivityStatusCode` | Status at stop. |
| `StatusDescription` | `string?` | Optional description associated with the status. |
| `StartTimeUtc` | `DateTime` | Start time in UTC. |
| `Duration` | `TimeSpan` | Elapsed time reported by the stopped activity. |
| `TraceId` | `ActivityTraceId` | W3C trace identifier. |
| `TraceState` | `string?` | W3C trace state from `Activity.TraceStateString` at stop, or `null` if absent. |
| `SpanId` | `ActivitySpanId` | W3C span identifier. |
| `ParentSpanId` | `ActivitySpanId` | W3C parent span identifier supplied by the runtime. |
| `Id` | `string` | Native activity ID, in the activity's ID format. |
| `ParentId` | `string?` | Native parent ID supplied by the runtime, if present. |
| `Tags` | `IReadOnlyDictionary<string, object?>` | Activity tag entries. |
| `Baggage` | `IReadOnlyDictionary<string, string?>` | Baggage visible at stop, including inherited items. The first value for each key wins, as in `Activity.GetBaggageItem`. Null keys are skipped. |
| `SpanEvents` | `IReadOnlyList<ActivityEventRecord>` | Events reported by the activity. |
| `Links` | `IReadOnlyList<ActivityLinkRecord>` | Links reported by the activity. |

The runtime supplies the identifiers. For hierarchical IDs, explicit parent contexts and assertions on trace flags, see the [identifier notes](design/api-decision.md#4-snapshot-ownership).

## ActivityEventRecord

| Property | Type | Meaning |
| --- | --- | --- |
| `Name` | `string` | Event name. A default `ActivityEvent` can supply a null name at runtime. |
| `Timestamp` | `DateTimeOffset` | Event timestamp. |
| `Tags` | `IReadOnlyDictionary<string, object?>` | Event tag entries. |

## ActivityLinkRecord

| Property | Type | Meaning |
| --- | --- | --- |
| `Context` | `ActivityContext` | Trace and span context supplied by the link. |
| `Tags` | `IReadOnlyDictionary<string, object?>` | Link tag entries. |

## MeasurementRecord

A snapshot of one measurement delivered by an instrument.

| Property | Type | Meaning |
| --- | --- | --- |
| `MeterName` | `string` | Name of the instrument's meter. |
| `InstrumentName` | `string` | Name of the instrument. |
| `InstrumentType` | `Type` | Concrete runtime type of the instrument, such as `Counter<long>` or `ObservableGauge<int>`. |
| `Unit` | `string?` | Unit supplied when creating the instrument. |
| `Description` | `string?` | Description supplied when creating the instrument. |
| `Value` | `object` | The boxed numeric value in its original type: `byte`, `short`, `int`, `long`, `float`, `double` or `decimal`. |
| `Tags` | `IReadOnlyDictionary<string, object?>` | Measurement tag entries. |

## Tags and snapshots

`Tags`, `Baggage`, `SpanEvents` and `Links` are read-only snapshot collections. Their backing storage is private and the wrappers expose only read-only collection interfaces.

SMALT copies tag entries when it captures a record, including the tags on activity events and links. Each key keeps its last value. Null keys are skipped and empty-string keys are retained. Tag values are copied as references when they are reference types, so changes to a mutable tag object can still be visible through an earlier record.

For listener and snapshot details, see the [API design notes](design/api-decision.md).
