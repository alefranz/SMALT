# Release notes

## `SMALT` `0.1.0`

What `SMALT` `0.1.0` contains:

- **Activity capture.** Completed activities of selected `ActivitySource`
  names, captured at stop as `ActivityRecord` snapshots — operation and
  display names, kind, status, start time and duration, trace/span/parent
  identifiers, the native `Id`, tags, span events and links
  ([api-decision.md §4](design/api-decision.md#4-snapshot-ownership)).
- **Metric capture.** Raw measurements of the instruments of selected
  `Meter` names (every instrument of a selected meter is intended to be
  enabled, subject to the publication-dispatch boundary — the delivery
  condition applies as recorded in §5) — the value in its original numeric
  type, the instrument's identity and the tags — as `MeasurementRecord`
  snapshots; no aggregates are computed
  ([§3](design/api-decision.md#3-selection-and-sampling),
  [§4](design/api-decision.md#4-snapshot-ownership)).
- **One combined collector.** `TestTelemetryCollector.Create` with
  `TestTelemetryOptions` — one object per scenario holding both signals;
  selection by exact name, several names unioned, frozen when `Create`
  completes ([§1](design/api-decision.md#1-the-combined-collector),
  [§3](design/api-decision.md#3-selection-and-sampling)).
- **`Clear`.** An atomic reset of both captured buffers between phases of
  one scenario, with the listeners and the frozen selection staying active
  ([§5](design/api-decision.md#5-reads-reset-and-disposal)).
- **Explicit observable pull.** `PullObservableInstruments()` walks the enabled
  list of the selected meters and records the values actually delivered and
  appended — one fresh raw record per delivered value; a further pull performs
  its own walk of the enabled list; reads never pull
  ([§6](design/api-decision.md#6-observable-instruments)).
- **Dual-runtime verification.** 133/133 on .NET 10 (`10.0.15`; originally
  qualified on the `10.0.11` probe baseline) and .NET 11 (`11.0.0`) with
  parallel execution enabled — including portable post-disposal activity
  sampling and capture stop on both runtimes even under the .NET 10
  source-construction race; the packed-consumer CI exercises the real
  package on both runtimes with the anti-masking checks
  ([§5](design/api-decision.md#5-reads-reset-and-disposal);
  [ci/README.md](../ci/README.md)).
- **Packaging.** Package, assembly and root namespace `SMALT`, `net10.0`,
  zero package dependencies, MIT licence, packed README and licence
  ([packaging.md](design/packaging.md)).
- **Consumer documentation and examples.** The consumer guide
  ([guide.md](guide.md)), the API reference ([api.md](api.md)), the agent
  reference ([agents.md](agents.md)), the support policy and known
  limitations ([support.md](support.md)) and the executable examples —
  including the SMALT + MELT activity/log correlation example
  ([examples/](../examples)).
