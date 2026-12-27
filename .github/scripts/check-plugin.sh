#!/usr/bin/env bash
# The published single file loads an app plugin: check-plugin.sh <aiflow executable>. It checks what the unit tests cannot:
# the plugin finds the contracts and .NET inside the single file, and its page is served from there. The same package without
# one of its rights in plugin.json must be refused with the name of that right.
set -euo pipefail

exe=$1
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

dotnet build "$root/dotnet/tests/Aiflow.TestPlugin" --configuration Release -warnaserror
cp -R "$root/dotnet/tests/Aiflow.TestPlugin/bin/Release/net10.0" "$work/plugin"
AIFLOW_LANG=en "$exe" --check-plugin "$work/plugin"

# a tool that is a method and one that is a script
AIFLOW_LANG=en "$exe" --check-plugin "$work/plugin" --tool idea | tee "$work/answer"
grep -qx 'idea' "$work/answer"
echo '{"title":"\"Забор\" & $HOME"}' >"$work/input.json"
AIFLOW_LANG=en "$exe" --check-plugin "$work/plugin" --tool publish --input "$work/input.json" | tee "$work/answer"
grep -qF '{"title":"\"Забор\" & $HOME"}' "$work/answer"

rights=$(sed -n -E 's/.*"rights": *\[([^]]*)\].*/\1/p' "$work/plugin/plugin.json" | tr -d '" \r' | tr ',' ' ')
test -n "$rights"
for right in $rights; do
  rest=$(for other in $rights; do [ "$other" = "$right" ] || printf '"%s",' "$other"; done)
  rm -rf "$work/noright"
  cp -R "$work/plugin" "$work/noright"
  sed -i -E "s/\"rights\": *\[[^]]*\]/\"rights\": [${rest%,}]/" "$work/noright/plugin.json"
  if AIFLOW_LANG=en "$exe" --check-plugin "$work/noright" 2>"$work/refusal"; then
    echo "a plugin without its right $right was not refused"
    exit 1
  fi
  cat "$work/refusal"
  grep -qF "\"$right\"" "$work/refusal"
done

# the plugins that this repository publishes: built as in app-plugins.sh
for project in "$root"/dotnet/app-plugins/*/*.csproj; do
  dotnet build "$project" --configuration Release -warnaserror
  AIFLOW_LANG=en "$exe" --check-plugin "$(dirname "$project")/bin/Release/net10.0"
done
