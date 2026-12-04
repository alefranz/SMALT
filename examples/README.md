# Examples

Executable examples for the [consumer guide](../docs/guide.md). The example
projects consume the packed **SMALT** package from a local feed (the
`packages` folder next to this file, see `NuGet.config`), and the
correlation example additionally references **MELT** from nuget.org. They
are kept out of `SMALT.slnx`, so `dotnet test` from the repository root
still runs only the core suite.

## Build and run from a fresh clone

From the repository root (the parent of this folder):

```sh
export NUGET_PACKAGES="$PWD/examples/nuget-cache"
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages
dotnet test examples/SMALT.Examples.slnx
```

The `NUGET_PACKAGES` export comes **first**, so the isolation is in effect
before any command can restore from the feed (including the pack's implicit
build restore). It restores into a **fresh** package cache instead of the
global NuGet one: a same-version local package can be masked by a stale
copy of the same version already in the global cache; the fixed
`examples/nuget-cache` path is a first-use path for the same reason — for a
same-version re-pack use a new directory (or delete the old one). The pack
step produces `examples/packages/SMALT.0.1.0.nupkg`, which
the example projects restore exclusively from the local `smalt-local` feed;
`examples/NuGet.config` clears global sources and inherited mappings and uses
`<packageSourceMapping>` so `SMALT` resolves only from `smalt-local` and all
other packages (`*`, including xUnit and MELT) resolve only from `nuget.org`.
`examples/nuget-cache` is a build artifact and is not committed.
