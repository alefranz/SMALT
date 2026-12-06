#!/usr/bin/env bash
#
# verify-packed-consumer.sh — anti-masking verification for the packed
# SMALT package.
#
# Proves that the packed consumer resolved the FRESHLY PACKED package from
# the local feed and an isolated NuGet cache — not a project reference, not
# a stale copy in the machine's global cache, and not a public package:
#
#   1. the consumer project carries no ProjectReference (a source build
#      would mask the package);
#   2. the freshly packed nupkg is present in the local feed;
#   3. the restored package lives in the ISOLATED NUGET_PACKAGES directory
#      (a stale global cache copy cannot be the resolved source);
#   4. the resolved SMALT version equals the packed version, in every
#      target framework of the consumer;
#   5. the restored nuspec declares no dependencies (zero transitive
#      dependencies);
#   6. the SMALT.dll in the restored package is byte-identical (sha256) to
#      the DLL the pack step just built;
#   7. lib/net10.0/SMALT.xml is present in the freshly packed .nupkg as
#      well-formed XML documenting public members, and both the packed and
#      restored XML files are byte-identical (sha256) to the freshly built
#      SMALT.xml;
#   8. the restored .nupkg in the isolated cache is byte-identical (sha256)
#      to the freshly packed feed artifact — the COMPLETE package, not just
#      the DLL (a same-version feed nupkg that differs in any other file —
#      README, nuspec, licence — would otherwise pass the DLL check);
#   9. .nupkg.metadata in the isolated cache records the local feed as its
#      restoring source;
#  10. ci/packed-consumer/NuGet.config and examples/NuGet.config declare
#      <clear /> and <packageSourceMapping> binding SMALT exclusively to
#      smalt-local and * to nuget.org;
#  11. a competing-source restore probe (substituting a modified same-version
#      SMALT .nupkg for nuget.org in an isolated cache) still resolves the
#      byte-identical local feed package for both NuGet.config files.
#
# Usage (run AFTER the consumer has been restored and tested):
#
#   bash ci/verify-packed-consumer.sh [NUGET_PACKAGES_DIR]
#
# The optional argument overrides the NUGET_PACKAGES environment variable
# (the CI workflow sets it per run so every restore is isolated). All paths
# are resolved relative to the repository root.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

consumer="ci/packed-consumer/SMALT.PackedConsumer.csproj"
feed="ci/packages"
pack_bin="src/SMALT/bin/Release/net10.0"

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { echo "ok: $*"; }

packages_dir="${1:-${NUGET_PACKAGES:-}}"
[ -n "$packages_dir" ] || fail "NUGET_PACKAGES is not set (pass the isolated cache directory as the first argument)"
[ -d "$packages_dir" ] || fail "NUGET_PACKAGES directory does not exist: $packages_dir"
packages_dir="$(cd "$packages_dir" && pwd)"

# 1. No project reference: a source build would mask the package.
if grep -q "ProjectReference" "$consumer"; then
    fail "$consumer contains a ProjectReference — the consumer must resolve SMALT as a package"
fi
ok "$consumer has no ProjectReference"

# 2. The expected version is the one the pack step declares, and the fresh
#    pack is in the local feed.
expected_version="$(sed -n 's/^[[:space:]]*<Version>\(.*\)<\/Version>[[:space:]]*$/\1/p' src/SMALT/SMALT.csproj | head -n 1)"
[ -n "$expected_version" ] || fail "could not read <Version> from src/SMALT/SMALT.csproj"

nupkg="$feed/SMALT.$expected_version.nupkg"
[ -f "$nupkg" ] || fail "fresh pack missing: $nupkg (run: dotnet pack src/SMALT/SMALT.csproj -c Release -o $feed)"
ok "fresh pack present: $nupkg"

# 3. The resolved copy lives in the isolated cache, nowhere else.
cache_dir="$packages_dir/smalt/$expected_version"
[ -d "$cache_dir" ] || fail "SMALT $expected_version was not restored into the isolated cache ($packages_dir) — the consumer did not restore from the fresh feed"
ok "restored into the isolated cache: $cache_dir"

# 4. The resolved version is exactly the packed version, in every target
#    framework of the consumer (no downgrade, no cached public package).
#    NOTE: use the same `dotnet` that built the consumer (on a machine with
#    side-by-side SDK roots, the SDK that owns the consumer's newest TFM).
work_tmp="$(mktemp -d)"
trap 'rm -rf "$work_tmp"' EXIT
resolved_json="$work_tmp/resolved.json"
dotnet list "$consumer" package --include-transitive --format json > "$resolved_json"
python3 - "$expected_version" "$resolved_json" <<'PY'
import json, sys
expected = sys.argv[1]
with open(sys.argv[2]) as f:
    data = json.load(f)
if data.get("problems"):
    print("FAIL: dotnet list package reported: " + data["problems"][0]["text"], file=sys.stderr)
    sys.exit(1)
# Current schema: projects[].frameworks[].{topLevelPackages,transitivePackages}.
# Fallback for older SDKs: project.{framework,dependencies[]}.
frameworks = []
for proj in data.get("projects", []):
    for fw in proj.get("frameworks", []):
        frameworks.append((fw.get("framework"),
                           fw.get("topLevelPackages", []),
                           fw.get("transitivePackages", [])))
if not frameworks and "project" in data:
    p = data["project"]
    if isinstance(p, dict):
        p = [p]
    for p in p:
        frameworks.append((p.get("framework"),
                           [{ "id": d["id"], "resolvedVersion": d.get("resolvedTo") } for d in p.get("dependencies", [])],
                           []))
if not frameworks:
    print("FAIL: no target frameworks in the dotnet list output", file=sys.stderr)
    sys.exit(1)
for name, top, trans in frameworks:
    direct = [p for p in top if p["id"] == "SMALT"]
    if len(direct) != 1:
        print(f"FAIL: expected exactly one direct SMALT in {name}, got {len(direct)}", file=sys.stderr)
        sys.exit(1)
    resolved = direct[0].get("resolvedVersion")
    if resolved != expected:
        print(f"FAIL: SMALT resolved to {resolved} in {name}, expected {expected}", file=sys.stderr)
        sys.exit(1)
    if any(p["id"] == "SMALT" for p in trans):
        print(f"FAIL: SMALT appears among the transitive packages of {name}", file=sys.stderr)
        sys.exit(1)
print(f"ok: SMALT resolved to exactly {expected} in {len(frameworks)} target framework(s)")
PY

# 5. Zero dependencies, from the restored nuspec. (An empty
#    <group targetFramework="..."/> container may be present; a
#    <dependency> ENTRY is not.)
nuspec="$cache_dir/smalt.nuspec"
[ -f "$nuspec" ] || fail "restored nuspec missing: $nuspec"
if grep -qi "<dependency " "$nuspec"; then
    fail "restored SMALT declares dependency entries — SMALT must carry none: $nuspec"
fi
ok "restored nuspec declares no dependencies"

# 6. The restored DLL is byte-identical to the freshly packed one.
pack_dll="$pack_bin/SMALT.dll"
cache_dll="$cache_dir/lib/net10.0/SMALT.dll"
[ -f "$pack_dll" ] || fail "fresh pack output missing: $pack_dll"
[ -f "$cache_dll" ] || fail "restored package has no lib/net10.0/SMALT.dll"
pack_hash="$(sha256sum "$pack_dll" | awk '{print $1}')"
cache_hash="$(sha256sum "$cache_dll" | awk '{print $1}')"
if [ "$pack_hash" != "$cache_hash" ]; then
    fail "restored SMALT.dll differs from the fresh pack (sha256 $cache_hash != $pack_hash) — stale or foreign copy"
fi
ok "SMALT.dll is byte-identical to the fresh pack (sha256 $pack_hash)"

# 7. lib/net10.0/SMALT.xml is present in the .nupkg, well-formed, and
#    byte-identical to the fresh pack in both the .nupkg and restored cache.
pack_xml="$pack_bin/SMALT.xml"
cache_xml="$cache_dir/lib/net10.0/SMALT.xml"
[ -f "$pack_xml" ] || fail "fresh pack XML documentation missing: $pack_xml"
[ -f "$cache_xml" ] || fail "restored package has no lib/net10.0/SMALT.xml"
pack_xml_hash="$(sha256sum "$pack_xml" | awk '{print $1}')"
cache_xml_hash="$(sha256sum "$cache_xml" | awk '{print $1}')"
if [ "$pack_xml_hash" != "$cache_xml_hash" ]; then
    fail "restored SMALT.xml differs from the fresh pack (sha256 $cache_xml_hash != $pack_xml_hash)"
fi
python3 - "$nupkg" "$pack_xml_hash" <<'PY'
import hashlib, sys, xml.etree.ElementTree as ET, zipfile

nupkg_path, expected_hash = sys.argv[1], sys.argv[2]
entry = "lib/net10.0/SMALT.xml"
with zipfile.ZipFile(nupkg_path, "r") as zf:
    if entry not in zf.namelist():
        sys.exit(f"FAIL: {entry} missing from {nupkg_path}")
    xml_bytes = zf.read(entry)

packed_hash = hashlib.sha256(xml_bytes).hexdigest()
if packed_hash != expected_hash:
    sys.exit(f"FAIL: packed {entry} differs from fresh pack (sha256 {packed_hash} != {expected_hash})")

root = ET.fromstring(xml_bytes)
members = root.findall("./members/member")
if not members:
    sys.exit(f"FAIL: {entry} has no <members>/<member> entries")

print(f"ok: {entry} is present in the .nupkg and byte-identical to the fresh pack (sha256 {packed_hash}, {len(members)} documented members)")
PY

# 8. The complete restored package is byte-identical to the fresh feed
#    artifact. NuGet keeps the restored .nupkg itself in the isolated cache;
#    comparing it covers every file the package carries — a same-version feed
#    nupkg missing, say, the declared README would otherwise still pass check
#    6 (identical DLL, different package bytes).
cache_nupkgs=()
for f in "$cache_dir"/*.nupkg; do
    [ -f "$f" ] && cache_nupkgs+=("$f")
done
[ "${#cache_nupkgs[@]}" -eq 1 ] || fail "expected exactly one restored .nupkg in $cache_dir, found ${#cache_nupkgs[@]}"
cache_nupkg="${cache_nupkgs[0]}"
feed_pkg_hash="$(sha256sum "$nupkg" | awk '{print $1}')"
cache_pkg_hash="$(sha256sum "$cache_nupkg" | awk '{print $1}')"
if [ "$feed_pkg_hash" != "$cache_pkg_hash" ]; then
    fail "restored .nupkg differs from the fresh pack (sha256 $cache_pkg_hash != $feed_pkg_hash) — stale or foreign package copy"
fi
ok "restored .nupkg is byte-identical to the fresh pack (sha256 $feed_pkg_hash)"

# 9. .nupkg.metadata records the local feed as the restoring source.
metadata_file="$cache_dir/.nupkg.metadata"
[ -f "$metadata_file" ] || fail "restored package metadata missing: $metadata_file"
python3 - "$metadata_file" "$feed" <<'PY'
import json, os, sys
meta_path, expected_feed = sys.argv[1], os.path.realpath(sys.argv[2])
with open(meta_path) as f:
    meta = json.load(f)
src = meta.get("source")
if not src:
    print(f"FAIL: .nupkg.metadata does not record a source: {meta_path}", file=sys.stderr)
    sys.exit(1)
if os.path.realpath(src) != expected_feed:
    print(f"FAIL: SMALT restored from {src!r}, expected {expected_feed!r}", file=sys.stderr)
    sys.exit(1)
print(f"ok: .nupkg.metadata records local feed source ({src})")
PY

# 10 & 11. Validate <packageSourceMapping> in both NuGet.config files and prove
#          offline against a competing same-version package on nuget.org that
#          both configs bind SMALT exclusively to smalt-local.
python3 - "$repo_root" "$feed" "$nupkg" "$expected_version" "$feed_pkg_hash" "$work_tmp" <<'PY'
import hashlib, json, os, subprocess, sys, xml.etree.ElementTree as ET, zipfile

repo_root, feed, nupkg, version, expected_hash, work_tmp = sys.argv[1:7]
feed_abs = os.path.realpath(feed)
configs = [
    ("packed-consumer", os.path.join(repo_root, "ci/packed-consumer/NuGet.config")),
    ("examples", os.path.join(repo_root, "examples/NuGet.config")),
]

def validate_nuget_config(label, path):
    tree = ET.parse(path)
    root = tree.getroot()
    pkg_sources = root.find("./packageSources")
    if pkg_sources is None:
        sys.exit(f"FAIL: {path} has no <packageSources>")
    children = list(pkg_sources)
    if not children or children[0].tag != "clear":
        sys.exit(f"FAIL: {path} <packageSources> must begin with <clear />")
    sources = {el.attrib.get("key"): el.attrib.get("value") for el in children if el.tag == "add"}
    if "smalt-local" not in sources or "nuget.org" not in sources:
        sys.exit(f"FAIL: {path} must define both 'smalt-local' and 'nuget.org'")

    mapping = root.find("./packageSourceMapping")
    if mapping is None:
        sys.exit(f"FAIL: {path} has no <packageSourceMapping>")
    map_children = list(mapping)
    if not map_children or map_children[0].tag != "clear":
        sys.exit(f"FAIL: {path} <packageSourceMapping> must begin with <clear />")

    mapped = {}
    for el in map_children:
        if el.tag == "clear":
            continue
        if el.tag != "packageSource":
            sys.exit(f"FAIL: unexpected element <{el.tag}> in <packageSourceMapping> of {path}")
        key = el.attrib.get("key")
        patterns = [p.attrib.get("pattern", "") for p in el.findall("./package")]
        mapped[key] = patterns

    if mapped.get("smalt-local") != ["SMALT"]:
        sys.exit(f"FAIL: {path} smalt-local mapping must be exactly ['SMALT'], got {mapped.get('smalt-local')!r}")
    if mapped.get("nuget.org") != ["*"]:
        sys.exit(f"FAIL: {path} nuget.org mapping must be exactly ['*'], got {mapped.get('nuget.org')!r}")
    if set(mapped.keys()) != {"smalt-local", "nuget.org"}:
        sys.exit(f"FAIL: {path} unexpected mapped sources: {sorted(mapped.keys())}")
    print(f"ok: {label} NuGet.config declares <clear /> and exclusive SMALT -> smalt-local mapping")
    return tree

competing_feed = os.path.join(work_tmp, "competing-feed")
os.makedirs(competing_feed, exist_ok=True)
competing_nupkg = os.path.join(competing_feed, f"SMALT.{version}.nupkg")
with zipfile.ZipFile(nupkg, "r") as zin, zipfile.ZipFile(competing_nupkg, "w") as zout:
    for item in zin.infolist():
        zout.writestr(item, zin.read(item.filename))
    zout.writestr("competing-marker.txt", b"competing-feed-copy")
competing_hash = hashlib.sha256(open(competing_nupkg, "rb").read()).hexdigest()
if competing_hash == expected_hash:
    sys.exit("FAIL: competing test nupkg unexpectedly matches expected hash")

for label, cfg_path in configs:
    tree = validate_nuget_config(label, cfg_path)
    root = tree.getroot()
    for el in root.findall("./packageSources/add"):
        if el.attrib.get("key") == "nuget.org":
            el.attrib["value"] = competing_feed
        elif el.attrib.get("key") == "smalt-local":
            el.attrib["value"] = feed_abs

    probe_dir = os.path.join(work_tmp, f"probe-{label}")
    probe_cache = os.path.join(work_tmp, f"cache-{label}")
    os.makedirs(probe_dir, exist_ok=True)
    os.makedirs(probe_cache, exist_ok=True)
    tree.write(os.path.join(probe_dir, "NuGet.config"))
    with open(os.path.join(probe_dir, "Probe.csproj"), "w") as f:
        f.write(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SMALT" Version="{version}" />
  </ItemGroup>
</Project>
""")
    env = os.environ.copy()
    env["NUGET_PACKAGES"] = probe_cache
    res = subprocess.run(
        ["dotnet", "restore", os.path.join(probe_dir, "Probe.csproj")],
        cwd=probe_dir,
        env=env,
        capture_output=True,
        text=True,
    )
    if res.returncode != 0:
        sys.exit(f"FAIL: competing-source probe restore failed for {label}:\n{res.stdout}\n{res.stderr}")

    pkg_dir = os.path.join(probe_cache, "smalt", version.lower())
    nupkgs = [os.path.join(pkg_dir, name) for name in os.listdir(pkg_dir) if name.endswith(".nupkg")] if os.path.isdir(pkg_dir) else []
    if len(nupkgs) != 1:
        sys.exit(f"FAIL: expected 1 restored .nupkg in {pkg_dir}, found {len(nupkgs)}")
    restored_hash = hashlib.sha256(open(nupkgs[0], "rb").read()).hexdigest()
    if restored_hash != expected_hash:
        sys.exit(f"FAIL: {label} restored competing/wrong SMALT .nupkg (sha256 {restored_hash} != {expected_hash})")
    with open(os.path.join(pkg_dir, ".nupkg.metadata")) as f:
        meta_src = json.load(f).get("source", "")
    if os.path.realpath(meta_src) != feed_abs:
        sys.exit(f"FAIL: {label} probe restored from {meta_src!r}, expected {feed_abs!r}")
    print(f"ok: {label} competing-source probe restored local SMALT (sha256 {restored_hash})")
PY

echo "anti-masking: all checks passed (SMALT $expected_version, isolated cache $packages_dir)"
