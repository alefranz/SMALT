# Support policy and known limitations

See the [release notes](release-notes.md) for changes in each version and the
[packaging decisions](design/packaging.md) for the dependency rationale.

## Support policy

- **Target framework:** `net10.0`.
- **Supported runtimes: .NET 10 and .NET 11.** The core suite is green on
  .NET 10 (`10.0.15`; originally qualified on the `10.0.11` probe baseline)
  and .NET 11 (`11.0.0`) with parallel execution enabled (133/133 on each),
  and the packed-consumer CI exercises the real package on each TFM on its
  corresponding runtime (12/12 per TFM).
- **How the `net10.0` assets serve .NET 11 consumers:** the package ships a
  single `lib/net10.0` asset. A .NET 11 consumer — an app or test project
  targeting `net11.0` — resolves it through the framework's ordinary
  forward-compatibility rules; a fresh `net11.0` consumer compiles against
  `lib/net10.0/SMALT.dll` and passes the quick starts on the .NET 11 runtime.
  A .NET 10 app may likewise run on a .NET 11 runtime via roll-forward (the
  initial local pack's smoke verification used `--roll-forward LatestMajor` —
  [packaging.md](design/packaging.md)).
- **No support commitment for earlier or other frameworks:** .NET 8 and
  .NET 9, .NET Framework and `netstandard` targets are not supported — the
  product baseline is `net10.0`.
- **Dependency policy:** the core runs on the framework's own
  `System.Diagnostics` and `System.Diagnostics.Metrics` APIs only. The
  package declares no dependencies, and a consumer resolves exactly
  `SMALT` — nothing transitive (no xUnit, no OpenTelemetry SDK, no
  family-library package).
- **Licence:** MIT.

## Known limitations

These are boundaries of `SMALT` `0.1.0`, recorded from the canonical
design note rather than invented here; the design note is the authority for
the mechanics, and the pointers name the section.

- **Version-pinned runtime observations.** A small set of tests — the nine
  carrying `[Trait("RuntimeScope", "VersionPinned")]` — assert runtime
  observations that differ between .NET 10 and .NET 11: .NET 11 stamps the
  `RandomTraceId` flag on runtime-generated W3C root ids (so the full W3C
  flag byte of a runtime-generated id is not portable); and at the raw
  `ActivitySource` / `ActivityListener` level, .NET 11 sweeps a disposed
  listener off a racing `ActivitySource` constructor while .NET 10 can retain
  a stale attachment (so `source.HasListeners()` in that mid-construction
  window differs between runtimes). **SMALT's own `TestTelemetryCollector`
  stops sampling and stops capturing new activities after `Dispose()` returns
  on both .NET 10 and .NET 11**, even when that stale .NET 10 attachment
  occurs (in-flight stop callbacks for activities started while active remain
  delivery-conditional on both runtimes). See the
  [disposal decisions](design/api-decision.md#5-reads-reset-and-disposal).
- **No portable parent-matching guarantee beyond the scoped typed relations.**
  `Id` and `ParentId` are captured verbatim as the runtime supplies them at
  stop, unrepaired — no general equality or inequality rule. The typed
  `TraceId`/`SpanId` relation (the child's `TraceId` equals the parent's, the
  child's `ParentSpanId` equals the parent's `SpanId`) is portable only in the
  common quick-start case — a child started under a live W3C-format parent,
  ordinary ambient start, no explicit context, no parent-id string, no
  identifier pre-read. Other configurations depend on the runtime behaviour
  outlined in the [snapshot decisions](design/api-decision.md#4-snapshot-ownership).
  Check the `Recorded` bit independently of the other trace flags.
- **Raw capture validates emission, not an OpenTelemetry pipeline.** SMALT
  captures raw activities (at stop) and raw measurements at the .NET
  instrumentation boundary. It computes no aggregates — no sum, count or
  bucketing (histogram bucket boundaries are advice only) — and it does not
  run or validate an OpenTelemetry SDK, exporter, collector or backend.
- **Observable collection is an explicit pull.** Enabled observable instruments
  of a selected meter deliver nothing until the test calls
  `PullObservableInstruments()`: the pull walks the enabled list and records the
  values actually delivered and appended; a further pull performs its own walk
  of the enabled list; reads never pull. Which instruments
  become enabled is the publication-dispatch boundary of
  [api-decision.md §3](design/api-decision.md#3-selection-and-sampling) —
  selection is not sufficient on its own — and the pull's behaviour is
  [api-decision.md §6](design/api-decision.md#6-observable-instruments).
- **Snapshot value sharing.** Tag values are shared references with the
  caller, not deep copies — a mutable value mutated after the snapshot
  moment is still visible through the record. That is the documented
  boundary (§4, decision b).
- **One collector per scenario.** The settled setup style is one
  `TestTelemetryCollector` per test scenario, held by the test; the code
  under test never receives it. Listeners are process-wide by name: distinct
  names prevent cross-capture (each collector can receive only its selected
  names' emissions), a shared name is deliberate interference, and distinct
  names do not insulate a meter's live publication dispatch from process-wide
  listener failures (§1, §3, §5).
