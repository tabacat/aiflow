#!/usr/bin/env bash
# The published single file loads an app plugin: check-plugin.sh <aiflow executable>. It checks what the unit tests cannot:
# the plugin finds the contracts and .NET inside the single file. The same package without its right in plugin.json must be
# refused with the name of the right.
set -euo pipefail

exe=$1
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

dotnet build "$root/dotnet/tests/Aiflow.TestPlugin" --configuration Release -warnaserror
cp -R "$root/dotnet/tests/Aiflow.TestPlugin/bin/Release/net10.0" "$work/plugin"
AIFLOW_LANG=en "$exe" --check-plugin "$work/plugin"

cp -R "$work/plugin" "$work/noright"
sed -i -E 's/"rights": *\[[^]]*\]/"rights": []/' "$work/noright/plugin.json"
if AIFLOW_LANG=en "$exe" --check-plugin "$work/noright" 2>"$work/refusal"; then
  echo "a plugin without its right was not refused"
  exit 1
fi
cat "$work/refusal"
grep -q '"secrets"' "$work/refusal"
