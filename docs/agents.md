# SMALT — reference for AI agents

**Status:** Compact, versioned reference for AI agents writing tests with **SMALT**
(_Spans and Metrics Assertion Library for Testing_) — a .NET testing library for
OpenTelemetry spans and metrics (activities and metric measurements), companion to
[MELT](https://github.com/alefranz/MELT) for logging.
Describes **`SMALT` `0.1.0`**. Target framework **`net10.0`**; zero dependencies; MIT licence. The
full API reference is [api.md](api.md). See the [guide](guide.md) for examples
and the [design decisions](design/api-decision.md) for API rationale.

**Do not teach or invent APIs that are not listed here.** The public surface is
exactly six types: `TestTelemetryCollector`, `TestTelemetryOptions`, `ActivityRecord`,
`ActivityEventRecord`, `ActivityLinkRecord`, `MeasurementRecord` (namespace `SMALT`;
no sink, no aliases).

## Supported runtimes and the portable/version-pinned distinction

The package targets `net10.0`; the suite is green on both **.NET 10** (`10.0.15`;
originally qualified on the `10.0.11` probe baseline) and **.NET 11** (`11.0.0`,
via roll-forward) with parallel execution enabled. The support policy — supported
runtimes, the dependency policy and what is out of scope — is in
[support.md](support.md#support-policy); the known limitations (including the
version-pinned observations below) are in [support.md](support.md#known-limitations).

- **Portable (assert freely):** the single `Create` setup path, typed collections,
  ordinary xUnit asserts, nested correlation via the **typed** `TraceId`/`SpanId`
  relations **in the common quick-start case** (a child started under a live
  W3C-format parent — an ordinary ambient start, no explicit context, no
  parent-id string, no identifier pre-read), the verbatim
  runtime-supplied `Id`/`ParentId` capture, the `Recorded` bit checked
  **independently of the other trace flags**, raw measurements, explicit
  `PullObservableInstruments`, `Clear`, and disposal semantics (records readable after disposal; in-flight
  stop callbacks for activities started while active may still deliver after
  `Dispose()` returns, provided the dispatch reaches the collector's callback
  and completes — delivery-conditional on both runtimes; new activities started
  after `Dispose()` returns are neither sampled nor captured on either .NET 10
  or .NET 11, including when a source's construction raced disposal).
- **Version-pinned (do not assert portably):** the full W3C flag byte of
  runtime-generated root ids (`.NET 11` stamps the `RandomTraceId` bit that `.NET 10`
  does not) and the raw runtime `ActivitySource.HasListeners()` stale-attachment
  observation in a mid-construction disposal race (on `.NET 10` the runtime can
  leave a disposed `ActivityListener` reference attached on the racing source,
  whereas `.NET 11` sweeps it off — SMALT's own `TestTelemetryCollector` still
  samples zero and captures zero new activities on both runtimes); beyond the common
  quick-start case above, nested correlation has no portable rule in either
  direction — every other configuration (a hierarchical parent, an explicit context,
  a parent-id string, or any pre-read) depends on the runtime behaviour described in
  [design/api-decision.md §4](design/api-decision.md#4-snapshot-ownership).
  In agent-written tests: match nested snapshots by typed ids in the quick-start
  case, never by flag-byte strings; a disposed collector stops sampling and capturing
  new activities on both runtimes. The nine version-pinned core tests carry
  `[Trait("RuntimeScope", "VersionPinned")]`.

## Installation

```sh
dotnet add package SMALT
```

The package identifier, assembly and root namespace are all `SMALT`, so consumer
code uses `using SMALT;` and installs from NuGet.org with the command above
(packaging decisions are recorded in [design/packaging.md](design/packaging.md)).

To test a local build from source instead, pack it into a local feed (`dotnet
pack src/SMALT/SMALT.csproj -c Release -o smalt-local-feed`, from a checkout of
the repository), add the feed with its **absolute** path (`dotnet nuget add
source "$(pwd)/smalt-local-feed" --name smalt-local`, still from the checkout
root — the user-level NuGet.Config stores the path verbatim, so a relative
path would resolve against that config's own folder), then, from the
consumer project, export a **fresh** package cache (`export
NUGET_PACKAGES="$(pwd)/smalt-nuget-cache"`) **before** adding the package —
`dotnet add package` restores immediately, so if the add ran first it could
resolve a stale copy of the same version from the global NuGet cache before
isolation began — and only then add it, restore and test under the same
isolation (`dotnet add package SMALT --version 0.1.0`, then
`dotnet restore` and `dotnet test`) — a same-version local package can be
masked by a stale copy of the same version in the global NuGet cache, and
the fixed path is a first-use path: for a same-version re-pack use a new
directory (or delete the old one) (the full steps are in the
[guide's local-feed installation subsection](guide.md#installing-from-a-local-feed)).
The repository's own executable examples run against the same pack:

```sh
export NUGET_PACKAGES="$PWD/examples/nuget-cache"
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages
dotnet test examples/SMALT.Examples.slnx
```

The `NUGET_PACKAGES` export comes **first**, so the isolation is in effect
before any command can restore from the feed. The `examples/nuget-cache`
path is a first-use path in the same sense: for a same-version re-pack use a
new directory (or delete the old one), or a stale same-version copy masks
the fresh pack again.

## Minimal working tests per signal

Each snippet is a test body: place it in a `[Fact]` method of a test class with the
usual usings (`using System.Diagnostics;`, `using System.Diagnostics.Metrics;`,
`using SMALT;`, `using Xunit;` — the exact set per signal is in the canonical file
referenced for each snippet).

**Activity** (canonical consumer test: `tests/SMALT.Tests/ActivityTest.cs`):

```csharp
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToActivitySource("My.Source"));
using var source = new ActivitySource("My.Source");

using var activity = source.StartActivity("ProcessOrder");
activity?.SetTag("order.id", 42);
activity?.Stop();

var record = Assert.Single(telemetry.Activities);
Assert.Equal("ProcessOrder", record.OperationName);
Assert.Equal(42, record.Tags["order.id"]);
```

**Measurement** (canonical consumer test: `tests/SMALT.Tests/CounterTest.cs`):

```csharp
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToMeter("My.Meter"));

using var meter = new Meter("My.Meter");
var counter = meter.CreateCounter<long>("orders.processed");
counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));

var measurement = Assert.Single(telemetry.Measurements);
Assert.Equal("orders.processed", measurement.InstrumentName);
Assert.IsType<long>(measurement.Value);
Assert.Equal(5L, measurement.Value);
Assert.Equal("standard", measurement.Tags["order.type"]);
```

**Observable instrument — pull explicitly** (canonical: `tests/SMALT.Tests/ObservablePullTests.cs`):

```csharp
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToMeter("My.Meter"));
using var meter = new Meter("My.Meter");

meter.CreateObservableGauge<int>("open.connections", () => 3);

Assert.Empty(telemetry.Measurements);          // reads never pull
telemetry.PullObservableInstruments();          // the only delivery path

Assert.Equal(3, Assert.Single(telemetry.Measurements).Value);
```

**Both signals in one scenario** (canonical: `tests/SMALT.Tests/BothSignalsTest.cs`):
one `Create` with both selections; assert `telemetry.Activities` and
`telemetry.Measurements` from the one collector.

## Preferred idioms

- One `TestTelemetryCollector` per test scenario, via `TestTelemetryCollector.Create(options => ...)`,
  held with `using`. The code under test never receives the collector — it creates its
  own `ActivitySource`/`Meter` and the collector listens to those names process-wide.
- Select by **exact name** (`ListenToActivitySource` / `ListenToMeter`), one call per
  name, chainable. Several names are unioned; matching is ordinal (case-sensitive);
  there is no prefix or namespace filter.
- **Use a distinct source and meter name per test** — the listener lists are
  process-wide, and parallel tests are isolated by name: a collector can
  receive only its selected names' emissions (a one-way exclusion — the core
  suite runs with xUnit parallel execution enabled). Distinct names do not
  insulate a meter's live publication dispatch from process-wide listener
  failures (§3).
- Assert with ordinary xUnit asserts on the typed collections:
  `Assert.Single(telemetry.Activities)`, `Assert.Equal(...)`, `Assert.IsType<long>(measurement.Value)`.
  No custom assertion DSL exists.
- Nested activities: the recommended portable assertion — verified on .NET 10
  and .NET 11 — is the **typed** identifier relation, scoped to the common
  quick-start case (a child started under a live W3C-format parent — an ordinary
  ambient start, no explicit context, no parent-id string, no identifier
  pre-read): the child's `TraceId` equals the parent's
  `TraceId`, and the child's `ParentSpanId` equals the parent's `SpanId`. Every
  other configuration — a hierarchical parent, an explicit context, a parent-id
  string, or any pre-read in any order — has no absolute rule in either
  direction, and the native `Id`/`ParentId` strings (the runtime's own supply,
  captured verbatim) admit no general equality or inequality rule.
  See the [snapshot decisions](design/api-decision.md#4-snapshot-ownership).
- Between phases of one scenario: `telemetry.Clear()` (listeners and selection stay
  active). At the end of the scenario: `Dispose` (records stay readable).
- Observable instruments: call `PullObservableInstruments()` explicitly, as many
  times as needed — the pull walks the enabled list of the selected meters and
  records the values actually delivered and appended (one fresh raw record per
  delivered value); a further pull performs its own walk of the enabled list;
  reads never pull.

## Common pitfalls

Every pitfall is pinned by a canonical test (names as in [api.md](api.md) →
Common failure cases; evidence is there):

- A missing capture is usually a **selection problem**: wrong name, case-only
  mismatch, selection added after `Create` (the selection is **frozen** at
  configuration completion), or the signal simply not opted in.
- **Unfinished activities are never captured** — the snapshot is taken at `Stop()`.
- **Forgetting the pull**: observable instruments deliver nothing until
  `PullObservableInstruments()` is called, and reads never pull.
- A **throwing MeasureFunc** makes the pull throw a single `AggregateException` with
  the original per-instrument inners — the per-instrument catch permits the walk
  to resume at the next enabled node; the non-throwing observables'
  measurements of that pull are recorded as the walk delivers them and are
  readable when the aggregate surfaces, provided no `Clear` is ordered between
  the append and the read.
- **Do not assert the full flag byte** of runtime-generated W3C ids (version-pinned,
  .NET 10 vs .NET 11), and do not expect the collector to set the `Recorded` bit —
  it samples `AllData` and never sets it.
- **Tag values are shared references**: a mutable value mutated after the snapshot
  moment is still visible through the record (documented boundary, not a bug).
- **A disposed collector stops sampling and capturing new activities on both
  runtimes** — even if an `ActivitySource` construction races `Dispose()` on .NET 10
  (where the runtime itself may still report `source.HasListeners() == true` for a
  stale listener attachment, unlike .NET 11). Do not assert `source.HasListeners()`
  on a mid-construction racing source portably; assert on `StartActivity` returning
  `null` (when no other listener is active) or on `telemetry.Activities`.
- A **shared name is deliberate interference**: two collectors selecting the
  same name — for activities, each append requires the dispatch to reach that
  collector's callback and the callback to complete; for measurements, the
  instrument must first have been enabled for each collector (the §3 enabling
  conditions), and for each emission the record-path traversal must reach that
  collector's callback and it must complete (§5). A dispatch reaches the
  listeners' callbacks in order and stops at the first throw — including a
  throw from a raw listener, not only a SMALT collector — so a later collector's
  callback never runs for that emission, while the abort itself undoes no
  append — subsequent buffer state depends on the operations that actually
  ran (for example a `Clear()` performed by a callback during that dispatch),
  and it says nothing about whether a later emission is delivered (the [delivery
  condition, design/api-decision.md §5](design/api-decision.md#5-reads-reset-and-disposal),
  the isolation bullets).

## Explicit limits

- SMALT captures at the .NET instrumentation boundary: **raw** activities (at stop)
  and **raw** measurements. It computes no aggregates — no sum, count or bucketing —
  and does not run or validate an OpenTelemetry SDK, exporter, collector or backend.
  Histogram bucket boundaries are advice only.
- It does not capture logs — that is [MELT](https://github.com/alefranz/MELT)'s job
  (MELT tests logs; SMALT tests activities and metrics; independent packages).
- No per-instrument filter, no prefix/namespace filter, no hosted/DI registration —
  selection is by exact name on the two option methods, and the collector is created
  by the test, never injected into the code under test.
- No deep copy of tag values; read-only (non-castable) snapshot surfaces; unfinished
  activities and unselected names are out of scope by design.

## Canonical tests per signal

| Signal / contract | Canonical test(s) (in `tests/SMALT.Tests/`) |
| --- | --- |
| Activity quick start | `ActivityTest.cs` (`ActivityTest`) |
| Counter / histogram (raw values, per recording) | `CounterTest.cs` (`CounterTest`), `HistogramTest.cs` (`HistogramTest`) |
| Both signals from one scenario | `BothSignalsTest.cs` (`BothSignalsTest`) |
| Selection, sampling, parent-id starts, lifetime, the disposal race | `CollectorLifetimeTests.cs` |
| Selection freeze at `Create` | `SelectionFreezeTests.cs` |
| Activity snapshot fidelity (fields, nesting, tags, events and links) | `ActivitySnapshotTests.cs` |
| Measurement snapshot semantics (identity, types, tag copy) | `MeasurementSnapshotTests.cs` |
| Meter selection and the publication-dispatch boundary | `MeterSelectionTests.cs` |
| Observable pull (successive pulls, no-op edges, throwing MeasureFunc, multi-value) | `ObservablePullTests.cs` |
| Activity concurrency (distinct names, shared-name interference, prefix reads, disposal windows) | `CollectorConcurrencyTests.cs` |
| Measurement concurrency (mirrors, observed-link rule, in-flight pull) | `MeasurementConcurrencyTests.cs` |
| `Clear` reset contract (two-phase, orderings, post-disposal) | `CollectorResetTests.cs` |
| Per-runtime behaviour probe (portable vs version-pinned) | `RuntimeBehaviorProbe.cs` (helper; the nine version-pinned tests carry `[Trait("RuntimeScope", "VersionPinned")]`) |

The spike suites (`ListenerSpikeTests.cs`, `MetricListenerSpikeTests.cs`,
`CopyAtStopSpikeTests.cs`, `OverlapAndAwaitSpikeTests.cs`) are the evidence base for
the design notes and are not part of the consumer-facing contract.
