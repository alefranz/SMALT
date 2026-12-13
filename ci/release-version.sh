#!/usr/bin/env bash
set -euo pipefail

# Require vMAJOR.MINOR.PATCH with optional SemVer prerelease identifiers.
# NuGet strips build metadata, so reject tags that include it.
tag="${1:-}"
number='(0|[1-9][0-9]*)'
identifier="($number|[0-9]*[A-Za-z-][0-9A-Za-z-]*)"
pattern="^v$number[.]$number[.]$number(-$identifier([.]$identifier)*)?$"
if [[ ! "$tag" =~ $pattern ]]; then
    echo "Expected a release tag such as v0.2.0 or v0.2.0-rc.1" >&2
    exit 1
fi

echo "${tag#v}"
