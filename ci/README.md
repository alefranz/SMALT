# CI: exercising the packed package

The workflow (`.github/workflows/ci.yml`, on push and pull request to `main`)
exercises the packed **SMALT** package end to end, so a packaging
defect cannot be masked by a project reference or a cached copy of the
package:

1. **Core suite** — `dotnet test SMALT.slnx` (133 tests, `net10.0`) on the
   .NET 10 runtime.
2. **Pack** — `dotnet pack src/SMALT/SMALT.csproj -c Release` into two local
   feeds: `ci/packages` (the packed consumer) and `examples/packages`
   (the examples).
3. **Packed consumer** — `ci/packed-consumer/` is a test project that
   multi-targets `net10.0;net11.0` and references **SMALT only as a
   `PackageReference`** (no project reference). It restores from the local
   feed (`ci/packed-consumer/NuGet.config` clears all sources and inherited
   source mappings, adds the feed plus nuget.org, and uses
   `<packageSourceMapping>` to bind `SMALT` exclusively to `smalt-local`
   and `*` to `nuget.org`) and runs:
   - the README quick starts (verbatim copies — `ActivityQuickStart.cs`,
     `MetricQuickStart.cs`), and
   - the portable contract checks
     (`ConsumerContractTests.cs`) — nested correlation through the typed
     `TraceId`/`SpanId` relations in the common quick-start case (a child
     started under a live W3C-format parent — an ordinary ambient start, no
     explicit context, no parent-id string, no identifier pre-read, see
     [api-decision.md §4](../docs/design/api-decision.md#4-snapshot-ownership)),
     the verbatim runtime-supplied
     `Id`/`ParentId` capture, the `Recorded` bit checked independently of
     the other trace flags, raw measurements, the explicit
     `PullObservableInstruments` freshness, the `Clear` reset-epoch
     behaviour, and ordinary disposal semantics (records readable after
     disposal; a source constructed after disposal captures nothing). All
     assertions hold on **both** runtimes — the nine version-pinned core
     tests (`RuntimeScope=VersionPinned`,
     [`docs/design/api-decision.md` §5](../docs/design/api-decision.md))
     are deliberately not asserted here.
   - a runtime proof: the running runtime's major version must match the
     assembly's target framework, so a `net10.0` run cannot silently roll
     forward onto .NET 11 (or vice versa).

   The workflow runs each TFM on its corresponding runtime
   (`dotnet test -f net10.0` / `-f net11.0`, with both SDKs installed).
4. **Anti-masking checks** — `ci/verify-packed-consumer.sh` fails the run
   if any of the following holds: the consumer carries a `ProjectReference`;
   the fresh nupkg is missing from the feed; the restored package is not in
   the isolated cache; the resolved `SMALT` version differs from the
   freshly packed version; the restored nuspec declares dependencies; the
   restored `SMALT.dll` is not byte-identical (sha256) to the freshly packed
   one; the restored `.nupkg` that NuGet keeps in the isolated cache is
   not byte-identical (sha256) to the freshly packed feed artifact — the
   complete package, not just the DLL (a same-version feed nupkg that lost,
   say, the declared README would otherwise still pass the DLL check);
   `.nupkg.metadata` does not record the local feed as its restoring source;
   either `ci/packed-consumer/NuGet.config` or `examples/NuGet.config` lacks
   `<clear />` or the exclusive `SMALT -> smalt-local` / `* -> nuget.org`
   `<packageSourceMapping>`; or an offline competing-source restore probe
   fails to pick the local feed over a modified same-version `SMALT`
   package on the `nuget.org` slot.
5. **Examples** — `dotnet test examples/SMALT.Examples.slnx` against the
   same fresh pack (16 tests, plus the MELT correlation test).

## Isolated cache (anti-masking)

The job sets `NUGET_PACKAGES` to a directory under the workspace, so every
restore in the run is isolated from the runner's global cache: a stale
`SMALT` local copy on the machine cannot be the resolved source. Both
`ci/packed-consumer/NuGet.config` and `examples/NuGet.config` clear all
sources and inherited mappings and use `<packageSourceMapping>` so `SMALT`
is resolved exclusively from the local feed (`smalt-local`) and all other
packages (`*`, such as xUnit, MELT, and the test SDK) are resolved
exclusively from `nuget.org` — preventing a published `SMALT` package on
`nuget.org` from masking the local package. The content-hash and
competing-source checks in `verify-packed-consumer.sh` verify both the
restored package bytes and the source mapping behaviour: even a poisoned
feed would have to produce a byte-identical `SMALT.dll` **and** a
byte-identical `.nupkg` to pass — the verifier compares the complete
restored package (the `.nupkg` NuGet keeps in the isolated cache), not
just the DLL.

## Running the flow locally

The consumer's `net11.0` target requires a .NET 11 SDK, and the .NET 10 SDK
cannot even restore a project that carries it — so locally, both TFMs of the
consumer are built and run from a single .NET 11 SDK root that also holds
the .NET 10 runtime; each TFM then runs natively on its corresponding
runtime, exactly as in the workflow (where both SDKs share one root):

```sh
# One-time: install the .NET 11 SDK and the .NET 10 runtime into one root.
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 11.0 --install-dir /tmp/dotnet11-sdk
bash /tmp/dotnet-install.sh --runtime dotnet --channel 10.0 --install-dir /tmp/dotnet11-sdk

# Isolated cache for the whole run (the stale-global-copy guard). The path
# is a FIRST-USE path: for a same-version re-pack use a new directory (or
# delete the old one), or a stale same-version copy masks the fresh pack.
export NUGET_PACKAGES="$PWD/.nuget-packages-ci"

# 1. Core suite (133 tests, .NET 10 SDK).
dotnet test SMALT.slnx

# 2. Pack into both local feeds.
dotnet pack src/SMALT/SMALT.csproj -c Release -o ci/packages
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages

# 3. Packed consumer: both TFMs from the .NET 11 SDK root, each on its
#    corresponding runtime (net10.0 on the .NET 10 runtime, net11.0 on
#    the .NET 11 runtime).
/tmp/dotnet11-sdk/dotnet test ci/packed-consumer/SMALT.PackedConsumer.csproj -f net10.0
/tmp/dotnet11-sdk/dotnet test ci/packed-consumer/SMALT.PackedConsumer.csproj -f net11.0

# 4. Anti-masking checks (the same dotnet that built the consumer must
#    resolve `dotnet` on PATH).
PATH=/tmp/dotnet11-sdk:$PATH bash ci/verify-packed-consumer.sh

# 5. Examples against the fresh pack (16 + 1 tests, .NET 10 SDK).
dotnet test examples/SMALT.Examples.slnx
```

All commands run from the repository root. The runtime proof test in
`ConsumerContractTests.cs` fails if a TFM runs on the wrong runtime, so the
consumer steps above are self-checking.

## Release publishing

Publishing to NuGet.org is automated by `.github/workflows/release.yml` when a
GitHub Release is published (`release: [published]`):

1. The `verify` job checks that the release tag (`v<Version>`) matches
   `<Version>` in `src/SMALT/SMALT.csproj`, runs the full core suite, packs
   `SMALT` once, exercises the packed consumer on `.NET 10` and `.NET 11`,
   runs `ci/verify-packed-consumer.sh` and the examples against that exact
   `.nupkg`, and uploads the verified package as a workflow artefact.
2. The `publish` job (in the `release` environment, with `id-token: write`)
   downloads the verified `.nupkg`, authenticates with NuGet.org Trusted
   Publishing via `NuGet/login@v1` (no long-lived API key), and pushes the
   package to `https://api.nuget.org/v3/index.json`.
