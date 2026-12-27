#!/usr/bin/env bash
# The catalog of the app plugins of this repository (dotnet/app-plugins/): the branch `app-plugins` with index.json and
# packages/<id>-<version>.zip, the source `github:tabacat/claude-plugins@app-plugins` (docs/plugins.md, "A catalog for others").
#
#   app-plugins.sh check <base>   a plugin that changed since the commit <base> must have a version that is not published yet
#   app-plugins.sh publish        builds and adds the versions that are not there; a published one never changes
#
# Runs in the repository of the current folder. Needs python3 (PYTHON: another name of it).
set -euo pipefail

command=${1:-}
branch=app-plugins
python=${PYTHON:-python3}
cd "$(git rev-parse --show-toplevel)"
work=$(mktemp -d)
trap 'git worktree remove --force "$work/tree" 2>/dev/null || true; rm -rf "$work"' EXIT

# Fetches the branch into $published: a commit, or empty when there is no branch. Fails when the remote does not answer.
published=
fetch() {
  local code=0
  git ls-remote --exit-code --heads origin "refs/heads/$branch" >/dev/null || code=$?
  if [ "$code" -eq 2 ]; then return 0; fi
  [ "$code" -eq 0 ] || return 1
  git fetch --quiet --depth 1 origin "refs/heads/$branch" || return 1
  published=$(git rev-parse FETCH_HEAD)
}

manifest() { # plugin folder, field
  "$python" -c 'import json, sys; print(json.load(open(sys.argv[1], encoding="utf-8"))[sys.argv[2]])' "$1/plugin.json" "$2" | tr -d '\r'
}

is_published() { # index.json, id, version
  "$python" - "$@" <<'EOF'
import json, sys
index, plugin, version = sys.argv[1:]
with open(index, encoding="utf-8") as file:
    plugins = json.load(file)["plugins"]
sys.exit(0 if any(p["id"] == plugin and v["version"] == version for p in plugins for v in p["versions"]) else 3)
EOF
}

# The same as a question; a broken index.json ends the script instead of being a "no".
known() {
  local code=0
  is_published "$@" || code=$?
  case "$code" in 0) return 0 ;; 3) return 1 ;; *) echo "cannot read index.json of $branch" >&2; exit 1 ;; esac
}

check() { # base
  git rev-parse --verify --quiet "$1^{commit}" >/dev/null || { echo "no commit $1" >&2; exit 1; }
  if ! fetch; then
    echo "::warning::the branch $branch cannot be read: the versions of the plugins are not checked"
    return
  fi
  if [ -z "$published" ]; then echo "nothing is published yet"; return; fi
  git show "$published:index.json" >"$work/index.json"

  local folder id version failed=0
  for folder in dotnet/app-plugins/*/; do
    folder=${folder%/}
    [ -f "$folder/plugin.json" ] || continue
    if git diff --quiet "$1" HEAD -- "$folder"; then continue; fi
    id=$(manifest "$folder" id)
    version=$(manifest "$folder" version)
    if known "$work/index.json" "$id" "$version"; then
      echo "::error file=$folder/plugin.json::$id $version is published already: raise \"version\" in $folder/plugin.json"
      failed=1
    else
      echo "$id $version is new"
    fi
  done
  return "$failed"
}

# Packs the build output and adds the version to index.json. The zip has the files in one order and without their times.
add() { # manifest, build output, tree
  "$python" - "$@" <<'EOF'
import hashlib, json, pathlib, sys, zipfile
manifest, output, tree = map(pathlib.Path, sys.argv[1:])
plugin = json.loads(manifest.read_text(encoding="utf-8"))
if not (output / "plugin.json").is_file():
    sys.exit(f"no plugin.json in {output}")

package = f"packages/{plugin['id']}-{plugin['version']}.zip"
target = tree / package
target.parent.mkdir(exist_ok=True)
with zipfile.ZipFile(target, "x", zipfile.ZIP_DEFLATED) as archive:
    for file in sorted(f for f in output.rglob("*") if f.is_file()):
        entry = zipfile.ZipInfo(file.relative_to(output).as_posix())
        entry.compress_type = zipfile.ZIP_DEFLATED
        entry.external_attr = 0o644 << 16
        archive.writestr(entry, file.read_bytes())

path = tree / "index.json"
index = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {"schema": 1, "plugins": []}
row = next((p for p in index["plugins"] if p["id"] == plugin["id"]), None)
if row is None:
    row = {"id": plugin["id"], "name": "", "description": "", "versions": []}
    index["plugins"].append(row)
row["name"] = plugin["name"]
row["description"] = plugin.get("description", "")
row["versions"].append({
    "version": plugin["version"], "api": plugin["api"], "file": package, "sha256": hashlib.sha256(target.read_bytes()).hexdigest(),
})
path.write_bytes((json.dumps(index, ensure_ascii=False, indent=2) + "\n").encode("utf-8"))
EOF
}

publish() {
  # a branch that only did not answer must not be made anew
  fetch || { echo "the branch $branch cannot be read" >&2; exit 1; }
  # a worktree: the credentials of the checkout are those of the push
  git worktree add --quiet --detach --no-checkout "$work/tree" HEAD
  if [ -n "$published" ]; then git -C "$work/tree" reset --quiet --hard "$published"; else git -C "$work/tree" read-tree --empty; fi

  local folder id version added=()
  for folder in dotnet/app-plugins/*/; do
    folder=${folder%/}
    [ -f "$folder/plugin.json" ] || continue
    id=$(manifest "$folder" id)
    version=$(manifest "$folder" version)
    if [ -f "$work/tree/index.json" ] && known "$work/tree/index.json" "$id" "$version"; then
      echo "$id $version is published already"
      continue
    fi
    dotnet build "$folder" --configuration Release -warnaserror
    add "$folder/plugin.json" "$folder/bin/Release/net10.0" "$work/tree"
    added+=("$id $version")
  done
  if [ ${#added[@]} -eq 0 ]; then echo "nothing to publish"; return; fi

  local message tree commit
  message=$(printf '%s, ' "${added[@]}")
  git -C "$work/tree" -c core.autocrlf=false add --all
  tree=$(git -C "$work/tree" write-tree)
  commit=$(GIT_AUTHOR_NAME='github-actions[bot]' GIT_AUTHOR_EMAIL='41898282+github-actions[bot]@users.noreply.github.com' \
    GIT_COMMITTER_NAME='github-actions[bot]' GIT_COMMITTER_EMAIL='41898282+github-actions[bot]@users.noreply.github.com' \
    git commit-tree "$tree" ${published:+-p "$published"} -m "${message%, }")
  git push --quiet origin "$commit:refs/heads/$branch"
  echo "published ${message%, }"
}

case "$command" in
  check) check "${2:?the base commit}" ;;
  publish) publish ;;
  *) echo "usage: app-plugins.sh check <base> | publish" >&2; exit 2 ;;
esac
