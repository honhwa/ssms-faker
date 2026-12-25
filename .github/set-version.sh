#!/usr/bin/env bash
# Sets the extension's version in both files that hold it: .github/set-version.sh 1.2.3
set -euo pipefail
version="${1:-}"
part='(0|[1-9][0-9]{0,3})'
[[ "$version" =~ ^$part\.$part\.$part$ ]] || { echo "Use a version like 1.2.3, not '$version'." >&2; exit 1; }

cd "$(dirname "$0")/.."
props=Directory.Build.props
manifest=src/SsmsFakeData/extension.vsixmanifest
sed -i -E "s|<Version>[^<]*</Version>|<Version>$version</Version>|" "$props"
sed -i -E "/<Identity /s| Version=\"[^\"]*\"| Version=\"$version\"|" "$manifest"
grep -qF "<Version>$version</Version>" "$props"
grep -qE "<Identity .* Version=\"${version//./\\.}\"" "$manifest"
