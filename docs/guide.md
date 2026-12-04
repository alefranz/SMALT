# SMALT consumer guide

<img src="../logo_large.png" alt="SMALT logo" width="256" height="256">

**SMALT** (_Spans and Metrics Assertion Library for Testing_) is a .NET testing
library for OpenTelemetry spans and metrics (activities and metric measurements).
Capture the instrumentation your application emits and inspect it with ordinary
test assertions. No OpenTelemetry collector or observability backend is needed
for these tests.

SMALT works at the .NET instrumentation boundary: it can capture what your code
emits through `ActivitySource` and `Meter` — completed activities at stop, and raw
measurements as their recordings are delivered to it — and nothing more. It is not
a Microsoft or OpenTelemetry product, and a passing SMALT test does not validate any
exporter, aggregator or backend (see [what a passing test proves](#what-a-passing-test-proves--and-what-it-does-not)).
For `Microsoft.Extensions.Logging`, use [MELT](https://github.com/alefranz/MELT)
— the companion library to this one, for logs.

The exact public contracts for the six exported types — signatures, semantics,
lifetime rules and the common failure cases — are in the
[API reference](api.md); the compact agent-oriented reference is in
[agents.md](agents.md). The design decisions behind the contracts described here
are recorded in [docs/design/api-decision.md](design/api-decision.md) (sections
§1–§6); packaging is recorded in
[docs/design/packaging.md](design/packaging.md); the support policy and the
known limitations are in [support.md](support.md), and what `0.1.0` contains is
in [release-notes.md](release-notes.md).

## Contents

- [Installation](#installation)
  - [Installing from a local feed](#installing-from-a-local-feed)
- [Quick starts](#quick-starts)
  - [Capturing an activity](#capturing-an-activity)
  - [Capturing a measurement](#capturing-a-measurement)
- [Using the collector in realistic tests](#using-the-collector-in-realistic-tests)
  - [Asynchronous code: nesting across an await](#asynchronous-code-nesting-across-an-await)
  - [Dependency injection](#dependency-injection)
- [Selecting what to capture](#selecting-what-to-capture)
- [Inspecting captured data](#inspecting-captured-data)
  - [Tags](#tags)
  - [Span events and links](#span-events-and-links)
  - [Numeric assertions](#numeric-assertions)
  - [Observable instruments](#observable-instruments)
- [Sampling and the Recorded bit](#sampling-and-the-recorded-bit)
- [Lifetime: disposal and Clear](#lifetime-disposal-and-clear)
- [Parallel tests and cross-test interference](#parallel-tests-and-cross-test-interference)
- [What a passing test proves — and what it does not](#what-a-passing-test-proves--and-what-it-does-not)
- [Correlating activities and logs with MELT](#correlating-activities-and-logs-with-melt)
- [The executable examples](#the-executable-examples)

## Installation

The NuGet package, assembly and root namespace are all **SMALT**, so consumer
code uses `using SMALT;` and installs from NuGet.org with:

```sh
dotnet add package SMALT
```

The package targets `net10.0`, is MIT-licensed, and has **no dependencies** —
it runs on the framework's own `System.Diagnostics` and `System.Diagnostics.Metrics`
APIs, so a consumer resolves exactly `SMALT` and nothing transitive (no
xUnit, no OpenTelemetry SDK, no companion-library package). Packaging decisions
are recorded in [packaging.md](design/packaging.md).

### Installing from a local feed

Contributors testing a local build from source can pack and restore `SMALT`
from a local feed instead of NuGet.org. The verified steps for a consumer
project are:

```sh
# 1. From a checkout of this repository, pack the local build into a local
#    feed (any folder works; the folder becomes the feed).
dotnet pack src/SMALT/SMALT.csproj -c Release -o smalt-local-feed

# 2. Still from the checkout root, add the feed as a package source using
#    its ABSOLUTE path ($PWD in PowerShell): `dotnet nuget add source`
#    stores the path verbatim in the user-level NuGet.Config, and a
#    relative path would resolve against that config's own folder, not
#    against this checkout.
dotnet nuget add source "$(pwd)/smalt-local-feed" --name smalt-local

# 3. From the consumer project, export a FRESH package cache BEFORE the
#    add: `dotnet add package` restores immediately, so the isolation must
#    be in effect when the add runs, or it can resolve a stale copy of the
#    same version from the global NuGet cache before isolation begins.
#    NUGET_PACKAGES points every restore — the add's immediate one, the
#    explicit one and the test's implicit restore — at a new directory
#    instead of the global NuGet cache, where a stale copy of the same
#    version could mask the newly packed local package ($env:NUGET_PACKAGES
#    in PowerShell). The fixed path is a FIRST-USE path: for a
#    same-version re-pack use a new directory (or delete the old one),
#    or the same masking returns.
export NUGET_PACKAGES="$(pwd)/smalt-nuget-cache"

# 4. Still from the consumer project, pin `--version 0.1.0` to explicitly
#    select the local package from `smalt-local`. The add's
#    immediate restore now runs under the isolation exported in step 3.
dotnet add package SMALT --version 0.1.0

# 5. Restore and test the consumer — every restore stays in the fresh
#    cache instead of the global NuGet one.
dotnet restore
dotnet test
```

[The executable examples](#the-executable-examples) run the repository's own
example tests against the same pack.

## Quick starts

One quick start per signal. Both are ordinary xUnit tests with a single setup
path — one `TestTelemetryCollector` created by `TestTelemetryCollector.Create`,
selected sources or meters, act, then ordinary assertions on `telemetry.Activities`
or `telemetry.Measurements`. The code under test never receives the collector:
it emits through its own `ActivitySource` or `Meter`, and the collector listens
to those names process-wide. These blocks are the executable examples, quoted
verbatim from [examples/SMALT.Examples](../examples/SMALT.Examples) (see
[the executable examples](#the-executable-examples) to build and run them).

### Capturing an activity

An activity is captured when it stops; an unfinished activity is not captured.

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

### Capturing a measurement

A measurement is captured when its recording is delivered to the collector — for
an enabled instrument of a selected meter, each delivered recording arrives as the
raw value, in its original numeric type, with the tags attached.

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

## Using the collector in realistic tests

### Asynchronous code: nesting across an await

A completed activity becomes visible at stop. On the emitting thread, `Stop()`
notifies the source synchronously before it returns, so a test that awaits work
which stopped the activity observes it afterwards with no extra synchronisation.
Tags and events set after an `await` belong to the same completed activity —
the snapshot is taken at stop, which is after the await completed.

```csharp
[Fact]
public async Task ActivityIsCapturedEvenWhenItsTagsAreSetAcrossAnAwait()
{
    const string sourceName = "SMALT.Examples.AsyncAwait";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));

    using var source = new ActivitySource(sourceName);

    var sut = new OrderService(source);

    await sut.ProcessOrderAsync(42);

    var record = Assert.Single(telemetry.Activities);
    Assert.Equal("ProcessOrder", record.OperationName);
    Assert.Equal(42, record.Tags["order.id"]);
    // The tag set after the await is captured too — the snapshot is
    // taken at stop, which is after the await completed.
    Assert.Equal("shipped", record.Tags["order.state"]);
}
```

(from `examples/SMALT.Examples/AsyncAndDiUsage.cs`; the `OrderService` in that
file is the "code under test", whose only dependencies are an
`ActivitySource` — see the DI test below.)

For ordinary nested starts under a live W3C parent, match the child's
`TraceId` to the parent's `TraceId` and the child's `ParentSpanId` to the
parent's `SpanId`. This holds on .NET 10 and .NET 11 for ambient starts
without an explicit context or parent-id string, provided the code does not
read the child's identifiers before stop. Other configurations depend on the
runtime's identifier handling. See the
[snapshot decisions](design/api-decision.md#4-snapshot-ownership).

### Dependency injection

SMALT is container-agnostic: it registers nothing and injects nothing. The code
under test receives its ordinary `ActivitySource` and `Meter` — from a DI
container, a factory, or inline — and the test's collector listens to the same
names. `Microsoft.Extensions.DependencyInjection` below is an **example-only**
reference; SMALT itself has no dependency on it (or on anything).

```csharp
[Fact]
public async Task ActivitiesEmitWhenTheSourceIsResolvedFromDependencyInjection()
{
    const string sourceName = "SMALT.Examples.DiContainer";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));

    // The code under test receives its ActivitySource from a DI
    // container. SMALT is not part of that container — it listens
    // process-wide to the exact source name.
    var provider = new ServiceCollection()
        .AddSingleton(new ActivitySource(sourceName))
        .AddSingleton<OrderService>()
        .BuildServiceProvider();

    var sut = provider.GetRequiredService<OrderService>();
    await sut.ProcessOrderAsync(7);

    var record = Assert.Single(telemetry.Activities);
    Assert.Equal(7, record.Tags["order.id"]);

    ((IDisposable)provider).Dispose();
}
```

(from `examples/SMALT.Examples/AsyncAndDiUsage.cs`.)

## Selecting what to capture

Selection is by **exact name** — one call per selected source or meter,
chainable: `ListenToActivitySource(name)` / `ListenToMeter(name)`. Matching is
ordinal (a case-only mismatch does not match), several names are unioned, and
there is no prefix or namespace filter. The selection is **frozen when
`Create` completes**: the collector copies the selected names, so mutating the
options instance afterwards has no effect on that collector's capture.

```csharp
[Fact]
public void SelectingSeveralNamesUnionedCapturesOnlyThoseSources()
{
    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource("SMALT.Examples.Selection.Orders")
               .ListenToActivitySource("SMALT.Examples.Selection.Shipping"));

    using var orders = new ActivitySource("SMALT.Examples.Selection.Orders");
    using var shipping = new ActivitySource("SMALT.Examples.Selection.Shipping");
    using var unrelated = new ActivitySource("SMALT.Examples.Selection.Unrelated");

    orders.StartActivity("PlaceOrder")?.Stop();
    shipping.StartActivity("Dispatch")?.Stop();
    unrelated.StartActivity("BackgroundSweep")?.Stop();

    var records = telemetry.Activities;
    Assert.Equal(2, records.Count);
    Assert.Contains(records, record => record.OperationName == "PlaceOrder");
    Assert.Contains(records, record => record.OperationName == "Dispatch");
    Assert.DoesNotContain(records, record => record.OperationName == "BackgroundSweep");
}
```

(from `examples/SMALT.Examples/SelectionAndNoisySources.cs`.)

### Noisy sources

A real process emits a lot of activity — health probes, background sweeps,
library-internal spans. The answer is narrow selection, not post-hoc filtering:
select only the source the test cares about, and the noise is simply never
captured. The same applies to meters: the collector's match is the frozen meter name, so
only the selected meters' instruments can be enabled by this collector — a
one-way exclusion: it enables nothing else, but selection is not sufficient
(the §3 publication-dispatch conditions still apply), and an unrelated meter is
excluded even when it shares an instrument name with a selected one. Distinct
names prevent cross-capture; they do not insulate a selected meter's live
publication dispatch from process-wide listener failures — the dispatch walks
the snapshot of the process-wide started listeners, invoking the callbacks it
reaches in order up to the first throw — so a throw from an earlier-started
one, raw or otherwise, can skip the collector's callback even under an
unrelated name (§3).

```csharp
[Fact]
public void ANoisySourceIsIgnoredWhenOnlyTheSourceUnderTestIsSelected()
{
    // A real process emits many activities. Select the narrow source the
    // test cares about; the noise is simply not selected.
    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource("SMALT.Examples.Selection.App"));

    using var app = new ActivitySource("SMALT.Examples.Selection.App");
    using var noisy = new ActivitySource("SMALT.Examples.Selection.HealthProbe");

    for (var i = 0; i < 5; i++)
    {
        noisy.StartActivity("Probe")?.Stop();
    }

    app.StartActivity("DoWork")?.Stop();

    var record = Assert.Single(telemetry.Activities);
    Assert.Equal("DoWork", record.OperationName);
    Assert.Equal("SMALT.Examples.Selection.App", record.SourceName);
}
```

Two further selection facts worth knowing:

- **The freeze is observable.** A name added through the retained options
  instance after `Create` returns has no effect — neither does it bring a
  listener into existence, nor does it match a newly constructed source:

  ```csharp
  [Fact]
  public void TheSelectionIsFrozenAtCreateSoLateAddsAreIgnored()
  {
      TestTelemetryOptions? retained = null;
      using var telemetry = TestTelemetryCollector.Create(options =>
      {
          retained = options;
          options.ListenToActivitySource("SMALT.Examples.Selection.Frozen");
      });

      // The options instance is still mutable, but this collector already
      // copied its selection: the late addition has no effect.
      retained!.ListenToActivitySource("SMALT.Examples.Selection.Late");

      using var frozen = new ActivitySource("SMALT.Examples.Selection.Frozen");
      using var late = new ActivitySource("SMALT.Examples.Selection.Late");

      frozen.StartActivity("FrozenWork")?.Stop();
      late.StartActivity("LateWork")?.Stop();

      var record = Assert.Single(telemetry.Activities);
      Assert.Equal("FrozenWork", record.OperationName);
  }
  ```

- **Listeners are lazy per signal.** The activity listener is created and
  registered only when at least one activity source is selected, and the meter
  listener only when at least one meter is selected. An activity-only collector
  therefore starts no meter listener at all.

There is no per-instrument filter: every instrument of a selected meter is
intended to be enabled. Enabling is subject to a delivery boundary — the
instrument's publication dispatch must reach the collector's callback and the
enable call must succeed — so a throw from an earlier-started listener's
`InstrumentPublished` callback can abort the live dispatch before the collector's
callback runs: the dispatch reaches the started listeners' callbacks in order
and stops at the first throw, so the instrument is not enabled for the collectors
that dispatch skipped — the abort does not itself undo the subscriptions it had
already installed, and whether a later emission is delivered to an already-enabled
collector is the delivery condition of
[api-decision.md §5](design/api-decision.md#5-reads-reset-and-disposal)
(recorded in
[api-decision.md §3](design/api-decision.md#3-selection-and-sampling)).

## Inspecting captured data

### Tags

Tag surfaces on both record types are read-only dictionaries
(`IReadOnlyDictionary<string, object?>`). Entries are copied at the snapshot
moment (stop for activities, the emission callback for measurements); the tag
**values** remain shared references with the caller — a mutable value mutated
after the snapshot moment is still visible through the record, and that sharing
is the documented boundary, not an oversight.

Duplicate keys collapse to the last value per key: the runtime permits the same
key twice (for example through two `AddTag` calls), and the snapshot keeps only
the last one. Null-key entries — which the runtime also permits — are skipped,
so one malformed entry does not abort the capture; empty-string keys are kept.
The surfaces implement only read-only collection interfaces: no mutable
interface is reachable, so no cast can modify the snapshot.

```csharp
[Fact]
public void DuplicateTagKeysCollapseToTheLastValue()
{
    const string sourceName = "SMALT.Examples.Inspection.Tags";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));
    using var source = new ActivitySource(sourceName);

    using var activity = source.StartActivity("RetryLoop");
    activity?.AddTag("retry.count", 1);
    activity?.AddTag("retry.count", 2);
    activity?.AddTag("retry.reason", "timeout");
    activity?.Stop();

    var record = Assert.Single(telemetry.Activities);
    // The runtime permits the same key twice; the snapshot keeps the last value.
    Assert.Equal(2, record.Tags["retry.count"]);
    Assert.Equal("timeout", record.Tags["retry.reason"]);
}
```

(from `examples/SMALT.Examples/EventsLinksAndTags.cs`.)

### Span events and links

Span events and links are captured as SMALT's own snapshot records
(`ActivityEventRecord` with `Name`, `Timestamp`, `Tags`; `ActivityLinkRecord`
with `Context`, `Tags`), whose tag entries are copied into read-only
dictionaries at the stop boundary. Writes through the original emitted structs
cannot reach the snapshot, and post-stop `AddEvent`/`AddLink` calls on the live
activity do not rewrite it. (`AddException` records its event under the name
`"exception"`.)

```csharp
[Fact]
public void SpanEventsAndLinksAreCapturedWithTheirCopiedTags()
{
    const string sourceName = "SMALT.Examples.Inspection.EventsLinks";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));
    using var source = new ActivitySource(sourceName);

    var linkedTraceId = ActivityTraceId.CreateRandom();
    var linkedSpanId = ActivitySpanId.CreateRandom();

    using var activity = source.StartActivity("Checkout");
    activity?.AddEvent(new ActivityEvent(
        "payment.authorized",
        DateTimeOffset.UtcNow,
        new ActivityTagsCollection { ["method"] = "card", ["amount"] = 1990 }));
    activity?.AddException(new InvalidOperationException("insufficient funds"));
    activity?.AddLink(new ActivityLink(
        new ActivityContext(linkedTraceId, linkedSpanId, ActivityTraceFlags.None),
        new ActivityTagsCollection { ["link.reason"] = "correlation" }));
    activity?.Stop();

    var record = Assert.Single(telemetry.Activities);

    var payment = Assert.Single(record.SpanEvents, spanEvent => spanEvent.Name == "payment.authorized");
    Assert.Equal("card", payment.Tags["method"]);
    Assert.Equal(1990, payment.Tags["amount"]);

    // AddException records the event under the name "exception".
    var exception = Assert.Single(record.SpanEvents, spanEvent => spanEvent.Name == "exception");
    Assert.Equal("insufficient funds", exception.Tags["exception.message"]);

    var link = Assert.Single(record.Links);
    Assert.Equal(linkedTraceId, link.Context.TraceId);
    Assert.Equal(linkedSpanId, link.Context.SpanId);
    Assert.Equal("correlation", link.Tags["link.reason"]);
}
```

(from `examples/SMALT.Examples/EventsLinksAndTags.cs`.)

### Numeric assertions

`MeasurementRecord.Value` is the raw value **in its original numeric type** —
the dispatch boxes, it does not convert. The supported types are `byte`,
`short`, `int`, `long`, `float`, `double` and `decimal`. Assert the type and
the value with ordinary xUnit assertions; no custom assertion DSL is involved.
The record also carries the instrument's identity, copied at emission: meter
name, instrument name, unit and description.

```csharp
[Fact]
public void MeasurementsPreserveTheirOriginalNumericType()
{
    const string meterName = "SMALT.Examples.Inspection.Numeric";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToMeter(meterName));
    using var meter = new Meter(meterName);

    meter.CreateCounter<int>("retries").Add(3);
    meter.CreateCounter<double>("latency", "ms").Add(12.5);
    meter.CreateCounter<decimal>("cost", "GBP").Add(19.99m);

    var retries = Assert.Single(telemetry.Measurements, measurement => measurement.InstrumentName == "retries");
    Assert.IsType<int>(retries.Value);
    Assert.Equal(3, retries.Value);

    var latency = Assert.Single(telemetry.Measurements, measurement => measurement.InstrumentName == "latency");
    Assert.IsType<double>(latency.Value);
    Assert.Equal(12.5, latency.Value);
    Assert.Equal("ms", latency.Unit);

    var cost = Assert.Single(telemetry.Measurements, measurement => measurement.InstrumentName == "cost");
    Assert.IsType<decimal>(cost.Value);
    Assert.Equal(19.99m, cost.Value);
}
```

Histograms are recorded the same way: each `Record` call whose recording is
delivered to the collector is one captured measurement — one raw record per
delivered recording — and explicit bucket boundaries are advice for an aggregator;
the capture holds the raw recorded value, so, for the recordings that reach the
collector, both sides of a boundary are observed individually (see [what a
passing test proves](#what-a-passing-test-proves--and-what-it-does-not)).

```csharp
[Fact]
public void HistogramRecordingsArriveAsRawValuesNotAggregates()
{
    const string meterName = "SMALT.Examples.Inspection.Histogram";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToMeter(meterName));
    using var meter = new Meter(meterName);

    // Explicit bucket boundaries are advice for an aggregator; the
    // capture holds the raw recorded value, so both sides of a
    // boundary are observed individually.
    var histogram = meter.CreateHistogram<double>(
        "request.duration",
        "s",
        "Request duration",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = new[] { 0.5, 1.0, 5.0 } });

    histogram.Record(0.25);
    histogram.Record(12.5);

    var measurements = telemetry.Measurements;
    Assert.Equal(2, measurements.Count);
    Assert.IsType<double>(measurements[0].Value);
    Assert.Equal(0.25, measurements[0].Value);
    Assert.IsType<double>(measurements[1].Value);
    Assert.Equal(12.5, measurements[1].Value);
}
```

(both from `examples/SMALT.Examples/NumericAssertions.cs`.)

### Observable instruments

Observable instruments (gauges, observable counters, observable up-down
counters) of a selected meter are intended to be enabled like every other
instrument — the §3 publication-dispatch boundary decides which of them are —
and the pull walks the enabled list of the selected meters: **nothing is
delivered until the test pulls**, so call
`telemetry.PullObservableInstruments()` — the pull re-invokes the MeasureFunc of
each enabled node its walk reaches. Each value actually delivered and appended
arrives as one fresh raw `MeasurementRecord` — the **current** value, with the
instrument's identity and copied tags — with no accumulation, delta or
deduplication across pulls (a further pull performs its own walk of the enabled
list).

**Reads never pull.** `Measurements` returns only what has already been
recorded; inspection does not invoke the code under test's MeasureFuncs, so a
read never turns an inspection into an act. A pull when no meter is selected,
and a pull after disposal, are no-ops. A MeasureFunc that throws does not stop
the pull: the per-instrument catch permits the walk to resume at the next
enabled node, and the pull then throws the runtime's single
`AggregateException` whose inner exceptions are the original per-instrument
exceptions — the non-throwing observables' measurements are recorded as the
walk delivers them and readable on catch, provided no `Clear` is ordered between
the append and the read ([api-decision.md §6](design/api-decision.md#6-observable-instruments)).

```csharp
[Fact]
public void ObservableValuesArriveOnlyOnAnExplicitPull_AndReadsNeverPull()
{
    const string meterName = "SMALT.Examples.Inspection.Observable";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToMeter(meterName));
    using var meter = new Meter(meterName);

    var invocations = 0;
    var openConnections = 3;
    meter.CreateObservableGauge<int>("open.connections", () =>
    {
        invocations++;
        return openConnections;
    });

    var inflight = 1;
    meter.CreateObservableUpDownCounter<int>("inflight.requests", () =>
    {
        invocations++;
        return inflight;
    });

    // Nothing is delivered before the first pull.
    Assert.Empty(telemetry.Measurements);

    telemetry.PullObservableInstruments();
    Assert.Equal(2, invocations);
    var firstPull = telemetry.Measurements;
    Assert.Equal(2, firstPull.Count);
    Assert.Equal(3, Assert.Single(firstPull, measurement => measurement.InstrumentName == "open.connections").Value);
    Assert.Equal(1, Assert.Single(firstPull, measurement => measurement.InstrumentName == "inflight.requests").Value);

    // A read never pulls: no further MeasureFunc invocation.
    _ = telemetry.Measurements;
    Assert.Equal(2, invocations);

    // Each pull re-invokes the MeasureFuncs and delivers the CURRENT
    // values as fresh raw records — no accumulation, delta or
    // deduplication across pulls.
    openConnections = 7;
    inflight = 2;
    telemetry.PullObservableInstruments();

    var all = telemetry.Measurements;
    Assert.Equal(4, all.Count);
    Assert.Equal(new object[] { 3, 7 },
        all.Where(measurement => measurement.InstrumentName == "open.connections")
           .Select(measurement => measurement.Value)
           .ToArray());
    Assert.Equal(new object[] { 1, 2 },
        all.Where(measurement => measurement.InstrumentName == "inflight.requests")
           .Select(measurement => measurement.Value)
           .ToArray());
}
```

(from `examples/SMALT.Examples/ObservableInstruments.cs`.)

## Sampling and the Recorded bit

The collector samples with `AllData` for both context starts and parent-id
starts: it requests full data (tags and events) **without setting the
`Recorded` flag**, and it never marks an activity as recorded on its own. A
test collector must not inject the downstream propagation behaviour that
`AllDataAndRecorded` carries.

The runtime supplies the activity's `Recorded` bit and the flags in its
captured `ParentId`. The values can differ. Check the `Recorded` bit on the
live activity independently of other flags, since the full byte can vary
across runtimes. See the
[snapshot decisions](design/api-decision.md#4-snapshot-ownership).

```csharp
[Fact]
public void TheCollectorRequestsFullData_WithoutSettingTheRecordedBit()
{
    const string sourceName = "SMALT.Examples.Lifecycle.Sampling";

    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));
    using var source = new ActivitySource(sourceName);

    using var activity = source.StartActivity("Probe");
    activity?.SetTag("probe", "on");
    activity?.Stop();

    var record = Assert.Single(telemetry.Activities);

    // Full data was requested: the tag is captured with the record.
    Assert.Equal("on", record.Tags["probe"]);

    // The collector samples with AllData, which requests full data without
    // setting the Recorded bit, so a root activity carries no Recorded bit
    // from this collector. The default id format is W3C, so the captured
    // native id is "00-{trace}-{span}-{flags}"; check only the Recorded bit
    // (0x01) of the flags byte — never the full byte (docs/design/api-decision.md
    // §3–§4).
    var flags = Convert.ToByte(record.Id[^2..], 16);
    Assert.Equal(0x00, flags & 0x01);
}
```

(from `examples/SMALT.Examples/SamplingDisposalAndInterference.cs`.)

## Lifetime: disposal and `Clear`

### Disposal

`Dispose` unregisters the listeners, so capture stops. **Records already
captured remain readable** — disposal does not clear them — and double
disposal is a no-op. Two qualifications carry over from the design record
([api-decision.md §5](design/api-decision.md#5-reads-reset-and-disposal)):

- **In-flight delivery is conditional.** Disposal does not drain callbacks
  already in flight: a stop dispatch already in flight at disposal for an
  activity started while the collector was active may still append its record
  after `Dispose` returns, provided the dispatch reaches the collector's
  callback and the callback completes. A test must not assert that an
  in-flight callback cannot run after disposal — only the observed-snapshot
  ordering the design record promises.
- **Post-disposal sampling and capture stop on both .NET 10 and .NET 11.**
  Even when an `ActivitySource` construction races `Dispose()` on .NET 10
  (where the runtime itself has no post-seed sweep and can leave a stale
  disposed `ActivityListener` attached on the racing source, whereas .NET 11
  sweeps it off), SMALT's disposed collector declines new attachments once
  disposal begins, returns `ActivitySamplingResult.None` from sampling
  callbacks, and skips capturing activities started after disposal. The
  collector therefore stops sampling and stops capturing new activities after
  `Dispose()` returns on **both** runtimes — whether construction is
  sequential after disposal or mid-construction racing disposal
  (`CollectorLifetimeTests.CollectorRace_SourceConstructedDuringDisposal_DisposedCollectorStopsSamplingAndCapturing`,
  `CollectorLifetimeTests.CollectorRace_StaleDisposedListenerAttachedOnSource_StopsSamplingAndCapturingAfterDisposal`,
  `CollectorLifetimeTests.CollectorRace_StaleDisposedListenerWithAnotherActiveListener_DoesNotUpgradeSamplingOrCaptureAfterDisposal`).
  Only the underlying raw `ActivitySource.HasListeners()` attachment
  observation in that stale-attachment window remains version-pinned between
  .NET 10 and .NET 11.

```csharp
[Fact]
public void CapturedRecordsRemainReadableAfterDisposal_AndNoNewCaptureHappens()
{
    const string sourceName = "SMALT.Examples.Lifecycle.Disposal";

    var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));
    using var source = new ActivitySource(sourceName);

    var before = source.StartActivity("BeforeDisposal");
    Assert.NotNull(before);
    before!.Stop();

    telemetry.Dispose();

    // Records already captured remain readable; disposal does not clear them.
    var record = Assert.Single(telemetry.Activities);
    Assert.Equal("BeforeDisposal", record.OperationName);

    // Capture has stopped: the listener is gone from the source, so a new
    // start is unobserved and returns null.
    var after = source.StartActivity("AfterDisposal");
    Assert.Null(after);
    Assert.Single(telemetry.Activities);
}
```

(from `examples/SMALT.Examples/SamplingDisposalAndInterference.cs`.)

### `Clear` versus `Dispose`

`Clear()` discards the records captured so far — activities and measurements
together, in one atomic reset — while the listeners and the frozen selection
stay active. A test can therefore drop setup captures between phases of a
single scenario without re-registering anything. Arrays returned by earlier
reads are stable snapshots and are unchanged by the reset. Every `Clear()` is
a reset point, not a callback barrier: an append ordered between two clears is
removed by the second. Clearing a collector that captured nothing, and
clearing twice in a row **with no intervening appends**, are no-ops — the
no-op holds only while the buffers are still empty — and a `Clear()` after
`Dispose` (which discards the remaining records, throws nothing, and does not
restart capture) is supported.

| | `Clear()` | `Dispose()` |
| --- | --- | --- |
| Captured records | discarded | **kept readable** |
| Listeners and selection | stay active; capture continues | unregistered; capture stops |
| Intended use | drop setup captures between phases of one scenario | end of the test scenario |

```csharp
[Fact]
public void ClearDiscardsCapturesWhileDisposalKeepsThem()
{
    const string sourceName = "SMALT.Examples.Lifecycle.Clear";

    var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(sourceName));
    using var source = new ActivitySource(sourceName);

    source.StartActivity("Setup")?.Stop();
    Assert.Single(telemetry.Activities);

    // Clear discards the captured records, and the listeners stay active:
    // the same source keeps capturing.
    telemetry.Clear();
    Assert.Empty(telemetry.Activities);

    source.StartActivity("PhaseTwo")?.Stop();
    var phaseTwo = Assert.Single(telemetry.Activities);
    Assert.Equal("PhaseTwo", phaseTwo.OperationName);

    telemetry.Dispose();
    // Disposal, by contrast, keeps what was captured.
    Assert.Equal("PhaseTwo", Assert.Single(telemetry.Activities).OperationName);
}
```

(from `examples/SMALT.Examples/SamplingDisposalAndInterference.cs`.)

## Parallel tests and cross-test interference

Listeners are registered **process-wide by name**, so parallel tests are
isolated by their names: a collector can receive only its selected sources'
stops and its selected meters' emissions (a one-way exclusion), and parallel
tests using **distinct** source and meter names do not cross-capture — though
distinct names do not insulate a meter's live publication dispatch from
process-wide listener failures: the dispatch walks the snapshot of the
process-wide started listeners, invoking the callbacks it reaches in order up
to the first throw — so a throw from an earlier-started one, raw or otherwise,
can skip a collector's callback even under an unrelated name (§3). Two collectors selecting the
**same** name: for activities, each append requires the dispatch to reach the
collector's callback and the callback to complete; for measurements, the
instrument must have been enabled for each collector (§3) and, for each
emission, the record-path traversal must reach that collector's callback and it
must complete (§5). A dispatch reaches the listeners' callbacks in order and
stops at the first throw — including a throw from a raw listener, not only a
SMALT collector's callback — so a later collector's callback never runs for that
emission, while the abort itself undoes no append — subsequent buffer state
depends on the operations that actually ran (for example a `Clear()` performed
by a callback during that dispatch), and it says nothing about whether a later
emission is delivered — which is what a shared name is *for*: deliberate
interference tests, nothing else.
Unrelated tests must use distinct names.

The guarantees a parallel test can rely on: each read is a stable snapshot
taken under the collector's gate — a read is entirely before or entirely after
each append, never a partial record; an array returned earlier is never
mutated by later appends, by a `Clear` reset, or by disposal; and within a
reset epoch, every read is a consistent prefix of the eventual append order.
These are the collector's own gate and snapshot mechanics, and they hold on
**both** .NET 10 and .NET 11 (the core test suite verifies them on both
runtimes). What is **not** guaranteed: real-time ordering around disposal (a
callback may run after `Dispose` returns), and append order across concurrent
emissions (gate-acquisition order, not emission order). These isolation and
ordering facts are verified in the core test suite and recorded in
[api-decision.md §5](design/api-decision.md#5-reads-reset-and-disposal).
The delivery condition itself is the **portable** precondition of the
late-delivery guarantee: a late stop or emission is captured only **provided
the dispatch reaches the collector's callback and the callback completes**
(§5) — the same precondition on both runtimes. Two runtime mechanics are
**version-pinned** — not a portable cross-runtime guarantee — and are
distinct: the runtime's own raw listener-attachment behaviour when an
`ActivitySource` construction races `ActivityListener.Dispose()` (on .NET 10 `source.HasListeners()` can remain `true` for a stale disposed
listener, whereas .NET 11 sweeps it off — SMALT's collector still stops
sampling and capturing new activities on both runtimes), recorded in the same
section; and the full flag byte in runtime-generated W3C IDs, described in
the [snapshot decisions](design/api-decision.md#4-snapshot-ownership).

```csharp
[Fact]
public void CollectorsWithDistinctNamesDoNotInterfere()
{
    const string nameA = "SMALT.Examples.Lifecycle.Alpha";
    const string nameB = "SMALT.Examples.Lifecycle.Beta";

    using var telemetryA = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(nameA));
    using var telemetryB = TestTelemetryCollector.Create(options =>
        options.ListenToActivitySource(nameB));
    using var sourceA = new ActivitySource(nameA);
    using var sourceB = new ActivitySource(nameB);

    sourceA.StartActivity("AlphaWork")?.Stop();
    sourceB.StartActivity("BetaWork")?.Stop();

    Assert.Equal("AlphaWork", Assert.Single(telemetryA.Activities).OperationName);
    Assert.Equal("BetaWork", Assert.Single(telemetryB.Activities).OperationName);
}
```

(from `examples/SMALT.Examples/SamplingDisposalAndInterference.cs`; the examples
suite runs with xUnit's parallel execution enabled, every example test uses
its own distinct names, and each test disposes its captures.)

## What a passing test proves — and what it does not

A passing SMALT test proves that **your code emitted the instrumentation the test
asserts** — the spans, events, attributes and measurements, at the .NET
instrumentation boundary. That is the job, and it is the honest one: no
collector, exporter or backend is involved in the test.

A passing SMALT test does **not** prove:

- anything about an OpenTelemetry SDK pipeline — SMALT observes the same .NET
  instrumentation boundary the SDK would, but it does not run the SDK and does
  not validate SDK processing, exporters or ingest, and SMALT's own records are
  not evidence that the SDK received the same emissions: a throw in one
  listener's callback can skip another listener's callback for the same
  emission (one shared dispatch walk per emission, not one independent
  dispatch per listener);
- anything about **aggregates**. The capture holds the measurements SMALT
  receives, as delivered — one raw record per delivered recording — not SDK
  aggregates: no sum, count or bucketing is computed, so, for the recordings
  SMALT receives, each repeated recording appears as its own raw record (a
  histogram's explicit bucket boundaries are advice only). Asserting on sums or
  buckets would be asserting on something SMALT never computes;
- anything about log output — that is
  [MELT](https://github.com/alefranz/MELT)'s job.

SMALT is not a Microsoft or OpenTelemetry product. The full list of known
limitations — including the version-pinned runtime observations — is in
[support.md](support.md#known-limitations).

## Correlating activities and logs with MELT

MELT tests logs; SMALT tests activities and metrics. They are independent
packages that do not depend on one another, but a test can use both to
correlate a logged operation with its span: the code under test receives a
logger from the MELT test factory and emits through its own `ActivitySource`,
and the test asserts that the identifiers SMALT captured for the activity appear
in the log entries MELT captured.

The example lives in
[examples/SMALT.Examples.MeltCorrelation](../examples/SMALT.Examples.MeltCorrelation)
and references MELT from nuget.org by **package reference** (the current stable
version at the time of writing is `2.0.1`, alongside `MELT.Xunit` for the
`LoggingAssert` helpers):

```csharp
using System;
using System.Diagnostics;
using MELT;
using SMALT;
using Microsoft.Extensions.Logging;
using Xunit;

namespace SMALT.Examples.MeltCorrelation
{
    public class ActivityLogCorrelation
    {
        [Fact]
        public void TheActivityIdsCapturedBySMALT_AppearInTheLogsCapturedByMELT()
        {
            // Arrange: SMALT captures the activity by source name; MELT captures the
            // log entries of the logger the code under test receives.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(SourceName));
            using var loggerFactory = TestLoggerFactory.Create();
            var logger = loggerFactory.CreateLogger<OrderProcessor>();
            using var source = new ActivitySource(SourceName);
            var sut = new OrderProcessor(source, logger);

            // Act
            sut.ProcessOrder("A-1001");

            // Assert — SMALT side: the completed activity is captured with its tag.
            var activity = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", activity.OperationName);
            Assert.Equal("A-1001", activity.Tags["order.id"]);

            // Assert — MELT side: the log entry carries the same identifiers.
            // Correlation holds: the span ids SMALT captured for the activity are
            // exactly the ids the SUT wrote into its log line.
            var logEntry = Assert.Single(loggerFactory.Sink.LogEntries);
            Assert.Equal(typeof(OrderProcessor).FullName, logEntry.LoggerName);
            LoggingAssert.Contains("OrderId", "A-1001", logEntry.Properties);
            LoggingAssert.Contains("TraceId", activity.TraceId.ToString(), logEntry.Properties);
            LoggingAssert.Contains("SpanId", activity.SpanId.ToString(), logEntry.Properties);
        }

        private const string SourceName = "SMALT.Examples.MeltCorrelation";
    }

    public sealed class OrderProcessor
    {
        private readonly ActivitySource _source;
        private readonly ILogger _logger;

        public OrderProcessor(ActivitySource source, ILogger logger)
        {
            _source = source;
            _logger = logger;
        }

        public void ProcessOrder(string orderId)
        {
            using var activity = _source.StartActivity("ProcessOrder");
            if (activity == null)
            {
                return;
            }

            activity.SetTag("order.id", orderId);
            _logger.LogInformation(
                "Processing order {OrderId} (trace {TraceId}, span {SpanId})",
                orderId,
                activity.TraceId.ToString(),
                activity.SpanId.ToString());
            activity.Stop();
        }
    }
}
```

The correlation is the point: the span identifiers SMALT captured for the
activity are exactly the identifiers the SUT wrote into its log line. Neither
library depends on the other — the example project simply references both.

## The executable examples

Every code block above is a contiguous excerpt of a compiling example test.
The examples live in [examples/](../examples) and are kept **out of the core
`SMALT.slnx`**, so `dotnet test` from the repository root still runs only the
core suite. The example projects consume the **packed** `SMALT` package
from a local feed (the `packages` folder next to the solution, configured by
`examples/NuGet.config`) — they exercise the real package a consumer would
restore — and the correlation example additionally references MELT from
nuget.org.

```text
examples/
├── NuGet.config                      # local feed + nuget.org
├── SMALT.Examples.slnx               # the examples' own solution
├── README.md                         # the build and run steps
├── packages/                         # populated by the pack step (not committed)
├── SMALT.Examples/                   # quick starts, async, DI, selection,
│                                     # events/links, tags, numeric, observable,
│                                     # sampling, disposal, Clear, interference
│   └── *.cs
└── SMALT.Examples.MeltCorrelation/   # the SMALT + MELT correlation example
    └── ActivityLogCorrelation.cs
```

From a fresh clone, from the repository root:

```sh
export NUGET_PACKAGES="$PWD/examples/nuget-cache"
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages
dotnet test examples/SMALT.Examples.slnx
```

The `NUGET_PACKAGES` export comes **first**, so the isolation is in effect
before any command below can restore from the feed (including the pack's
implicit build restore). It restores into a **fresh** package cache instead
of the global NuGet one — a same-version local package can be masked by a
stale copy of the same version already in the global cache; the fixed
`examples/nuget-cache` path is a first-use path for the same reason — for a
same-version re-pack use a new directory (or delete the old one). The pack
step produces `examples/packages/SMALT.0.1.0.nupkg`, which
the example projects restore from the local feed; xUnit and MELT resolve
from nuget.org. `examples/packages` and `examples/nuget-cache` are build
artifacts and are not committed.
