# SMALT

<!-- markdownlint-disable no-inline-html -->
<img align="right" width="256" height="256" src="logo_large.png" alt="A blue magnifying glass inspecting cyan and white telemetry trace bars with an orange dot and a white checkmark, set against a dark navy background" />
<!-- markdownlint-enable no-inline-html -->

_Testing Library for .NET OpenTelemetry Metrics and Traces._

[![SMALT NuGet](https://img.shields.io/nuget/v/SMALT?label=SMALT&logo=nuget)](https://www.nuget.org/packages/SMALT/)

A minimal .NET 10 testing library for OpenTelemetry metrics and traces — letting tests capture completed activities and raw metric measurements from explicitly named `ActivitySource` and `Meter` instances and inspect them with ordinary assertions. SMALT validates emitted .NET instrumentation at the `System.Diagnostics` / `System.Diagnostics.Metrics` boundary; it computes no aggregates and does not run or validate an OpenTelemetry SDK, exporter, collector or observability backend. For `Microsoft.Extensions.Logging`, use its companion library [MELT](https://github.com/alefranz/MELT).

## Installation

The NuGet package, assembly and root namespace are all **SMALT**, so consumer code uses `using SMALT;` and installs from NuGet.org with:

```sh
dotnet add package SMALT
```

The package targets `net10.0`, is MIT-licensed, and has **no dependencies** — it runs on the framework's own `System.Diagnostics` and `System.Diagnostics.Metrics` APIs, so a consumer resolves exactly `SMALT` and nothing transitive (no xUnit, no OpenTelemetry SDK, no companion-library package). For `Microsoft.Extensions.Logging`, use [MELT](https://github.com/alefranz/MELT) (the two packages are independent and do not depend on one another).

Contributors testing a local build from source can pack and restore from a local feed instead — see [Installing from a local feed](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/guide.md#installing-from-a-local-feed) in the consumer guide.

## Quick starts

The consumer guide — [docs/guide.md](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/guide.md) — covers selection, events and links, tags, numeric assertions, observable instruments, sampling, disposal, `Clear` and parallel-test isolation, with every block backed by a compiling example in [examples/](https://github.com/alefranz/SMALT/tree/v0.1.0/examples). The API reference — the exact public contracts for the six exported types, plus the common failure cases — is in [docs/api.md](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/api.md), and the compact agent-oriented reference is in [docs/agents.md](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/agents.md).

### Activity

```csharp
using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples
{
    public class ActivityQuickStart
    {
        [Fact]
        public void CompletedActivityIsCaptured()
        {
            // Arrange: select the activity source by its exact name.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Examples.ActivityQuickStart"));

            using var source = new ActivitySource("SMALT.Examples.ActivityQuickStart");

            // Act: the code under test emits through the source.
            using var activity = source.StartActivity("ProcessOrder");
            activity?.SetTag("order.id", 42);
            activity?.Stop();

            // Assert: ordinary xUnit assertions on the captured record.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
        }
    }
}
```

### Metric

```csharp
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Examples
{
    public class MetricQuickStart
    {
        [Fact]
        public void EmittedMeasurementIsCaptured()
        {
            // Arrange: select the meter by its exact name.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Examples.MetricQuickStart"));

            // Act: the code under test records through the meter.
            ProcessOrder();

            // Assert: ordinary xUnit assertions on the captured measurement.
            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(5L, measurement.Value);
            Assert.Equal("standard", measurement.Tags["order.type"]);
        }

        private static void ProcessOrder()
        {
            using var meter = new Meter("SMALT.Examples.MetricQuickStart");
            var counter = meter.CreateCounter<long>("orders.processed");
            counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));
        }
    }
}
```

## Activity capture and sampling

Activity sources are selected by exact name (`ListenToActivitySource(name)`); several names are unioned. Selection is frozen when `Create` completes — mutating the options instance afterwards has no effect on capture (`docs/design/api-decision.md` §3). An activity is captured when it stops — unfinished activities are not captured — and captured records remain readable after the collector is disposed. Disposal stops sampling and stops capturing new activities on both .NET 10 and .NET 11 — including when an `ActivitySource` construction races `Dispose()` on .NET 10 (where the runtime itself can retain a stale listener reference that .NET 11 sweeps off) — while late delivery carries the delivery-conditional, observed-snapshot qualifications of [`docs/design/api-decision.md` §5](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/design/api-decision.md#5-reads-reset-and-disposal): a stop already in flight at disposal for an activity started while the collector was active may still deliver a record after `Dispose` returns (subject to the delivery condition, on both runtimes). Starts carrying a parent id, W3C or hierarchical, are captured like any other start.

The collector samples with `AllData` to request tags and events without setting the `Recorded` flag. The runtime supplies the live activity's `Recorded` bit and the captured `ParentId` flags, which can differ.

## Activity snapshots

A captured `ActivityRecord` preserves the completed activity's details: operation and display names, source, kind, status and description, start time and duration, trace/span/parent identifiers, the native activity `Id`, tags, links and span events. The snapshot is an entry-level copy taken at stop, so later changes to the source activity do not rewrite it. Links and span events are captured as snapshot records (`ActivityLinkRecord`, `ActivityEventRecord`) whose tag entries are copied into read-only dictionaries — writes through the original emitted structs cannot reach them — while tag values remain shared references with the caller: a mutable value mutated after stop is still visible through the record. Duplicate tag keys collapse to the last value per key (`AddException` can supply duplicate event keys). Null-key tag entries — which the runtime permits through `AddTag`, `AddException`'s `TagList`, and defaulted event/link tag slots — are skipped, so one malformed entry does not abort the capture; empty-string keys are kept. The `Tags`, `SpanEvents` and `Links` surfaces implement only read-only interfaces: no mutable collection interface is reachable, so no cast can modify the snapshot.

Parent identifiers are captured as the runtime supplies them at stop. The capture order is `TraceId`, then `ParentId`, then `ParentSpanId`. The [snapshot decisions](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/design/api-decision.md#4-snapshot-ownership) explain when typed identifiers can be used for correlation.

## Metric capture

Meters are selected by exact name (`ListenToMeter(name)`); several names are unioned, and the selection is frozen when `Create` completes, as for activity sources (`docs/design/api-decision.md` §3). A meter listener is created and started only when at least one meter is selected (§1) — an activity-only collector starts no meter listener at all. There is no per-instrument filter: every instrument of a selected meter is intended to be enabled, subject to the publication-dispatch boundary — enabling requires the publication dispatch to reach the collector's `InstrumentPublished` callback AND the `EnableMeasurementEvents` call to succeed, and a throw from an earlier-started listener's `InstrumentPublished` aborts the live dispatch before the later callbacks run, so that instrument is not enabled, by that dispatch, for the collectors whose `InstrumentPublished` the dispatch did not reach (the dispatch invokes the callbacks it reaches, in order, up to the first throw; the abort does not itself undo the subscriptions it had already installed, and it does not determine their later state — that depends on the runtime operations that actually ran — and a later-started collector's `Start` replay of a still-registered meter is a separate discovery path), with the throw propagating to the instrument-creating thread (`docs/design/api-decision.md` §3).

A captured `MeasurementRecord` carries the raw measurement: the instrument's identity (meter name, name, unit and description, copied at emission time), the value in its original numeric type (`byte`, `short`, `int`, `long`, `float`, `double` or `decimal`), and the tags copied at emission time. The tag copy mirrors the activity snapshot decisions (§4): duplicate keys collapse to the last value per key, null-key entries are skipped and the measurement is kept, tag values remain shared references with the caller, and the `Tags` surface implements only read-only interfaces, so no cast can modify the snapshot. Histogram bucket boundaries are advice only: the captured value is the raw recorded value. The capture holds the measurements SMALT receives, as delivered — one raw record per delivered recording — not SDK aggregates: no sum, count or bucketing is computed, so, for the recordings SMALT receives, each repeated recording appears as its own raw record.

Reads of `Activities` and `Measurements` are stable snapshots: each read returns a stable snapshot taken under the collector's gate, so a read is entirely before or entirely after each append (never a partial record), and an array returned earlier is never mutated by later appends, by a `Clear` reset, or by disposal. Disposal and late delivery carry the delivery-conditional, observed-link qualifications of `docs/design/api-decision.md` §5 — unlike the activity stop's pinned dispatch snapshot, the record path walks the instrument's subscription list live and lock-free, so the delivery condition is about the link the walker observes, not real-time ordering — and so: captured records remain readable after `Dispose`, and a measurement racing disposal is captured only if the dispatch reaches the collector's callback and it completes — an observable pull racing disposal may still append after `Dispose` returns (its walk holds the enabled-list node), subject to that same delivery condition (the pull's dispatch reaches the collector's callback and the callback completes), but delivery across a disposal race is not unconditional.

Observable instruments (gauges, observable counters, observable up-down counters) of a selected meter are intended to be enabled like every other instrument (the publication-dispatch boundary decides which of them are), and the pull walks the enabled list of the selected meters: call `telemetry.PullObservableInstruments()` — the pull re-invokes the MeasureFunc of each enabled node its walk reaches, and each value actually delivered and appended arrives as one fresh raw `MeasurementRecord` (the current value, with the instrument's identity and copied tags), with no accumulation, delta or deduplication across pulls (a further pull performs its own walk of the enabled list). Reads never pull: `Measurements` returns only what has already been recorded, so inspection does not invoke the SUT's MeasureFuncs. A pull when no meter is selected, and a pull after disposal, are no-ops (captured records remain readable after disposal). A MeasureFunc that throws does not stop the pull: the per-instrument catch permits the walk to resume at the next enabled node — the non-throwing observables' measurements of that pull are recorded as the walk delivers them and are readable when the pull throws, provided no `Clear` is ordered between the append and the read — and the pull then throws a single `AggregateException` whose inner exceptions are the original per-instrument exceptions. Observable instruments of unselected meters are never enabled by the collector and never pulled (`docs/design/api-decision.md` §6).

## Clearing captured data between phases

`telemetry.Clear()` discards the records captured so far — activities and measurements together, in one atomic reset — while the listeners and the frozen selection stay active, so a test can drop setup captures between phases of a single scenario without re-registering anything. A concurrent emission is not a barrier: the collector's gate serialises the reset against each append but does not order it, so a record whose append is ordered before the reset is discarded and one whose append is ordered after it survives in the fresh lists; a read after `Clear` sees only post-reset records, and each surviving append still appears whole, never partial. Arrays returned by earlier reads are stable snapshots and are unchanged by the reset. Clearing a collector that captured nothing, clearing twice, and a `Clear()` after `Dispose` — the `Clear()` discards the remaining records, throws nothing, and does not restart capture, while `Dispose` alone keeps the captured records readable — are all supported (`docs/design/api-decision.md` §5, the clear bullet; `tests/SMALT.Tests/CollectorResetTests.cs`).

## Build and test

Run from the root of this repository:

```sh
dotnet build
dotnet test
```

Continuous integration additionally exercises the packed `SMALT` `0.1.0` package on both runtimes — pack, isolated-cache restore into a separate consumer, the README quick starts, the portable contract checks and the anti-masking assertions ([`ci/README.md`](https://github.com/alefranz/SMALT/blob/v0.1.0/ci/README.md)).

## Packaging, support and release notes

- [Packaging decisions](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/design/packaging.md)
- **Support policy and known limitations:** supported runtimes, the dependency policy and known limitations are in [`docs/support.md`](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/support.md).
- **Release notes:** what `SMALT` `0.1.0` contains is recorded in [`docs/release-notes.md`](https://github.com/alefranz/SMALT/blob/v0.1.0/docs/release-notes.md).
