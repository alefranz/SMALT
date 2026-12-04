# Contributor checks

Run the core suite from the repository root with `dotnet test SMALT.slnx`.

## Verify the packed package

CI also tests SMALT as a NuGet dependency. To reproduce that check, install the .NET 11 SDK and the .NET 10 and .NET 11 runtimes in the same .NET installation, then run these commands from the repository root.

```sh
export NUGET_PACKAGES="$(mktemp -d)"

dotnet test SMALT.slnx
dotnet pack src/SMALT/SMALT.csproj -c Release -o ci/packages
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages

dotnet test ci/packed-consumer/SMALT.PackedConsumer.csproj -f net10.0
dotnet test ci/packed-consumer/SMALT.PackedConsumer.csproj -f net11.0
bash ci/verify-packed-consumer.sh

dotnet test examples/SMALT.Examples.slnx
```

The packed consumer runs the quick starts and checks the public API on each target's runtime. NuGet source mapping directs SMALT restores to the local feed. The verification script checks that the restored package matches the pack and that the source mapping still works when another feed offers the same version. Use a fresh cache for each run to avoid reusing an earlier build of the same version.

## Preview the documentation

With Node.js 22 installed, run these commands from the repository root.

```sh
cd docs
npm ci
npm run docs:dev
```

Use `npm run docs:build` for the production build. The [docs workflow](../.github/workflows/docs.yml) builds pull requests and deploys the site to GitHub Pages from `main`. The repository's Pages source must be set to **GitHub Actions**.

## Publishing a release

Publishing a GitHub Release starts the [release workflow](../.github/workflows/release.yml). It checks that the release tag matches the package version, verifies the packed package and uploads the tested package to NuGet.org through Trusted Publishing.

See the [packaging decisions](../docs/design/packaging.md) for package metadata and the [API decisions](../docs/design/api-decision.md) for the capture contract.
