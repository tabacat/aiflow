#!/usr/bin/env bash
# Tests of .github/scripts/app-plugins.sh in a temporary git repository with a local bare origin. A stub of dotnet on PATH
# "builds" a plugin: its output is plugin.json and a library with the text of the source. Needs python3 (or PYTHON).
set -euo pipefail

script="$(cd "$(dirname "$0")/.." && pwd)/app-plugins.sh"
python=${PYTHON:-python3}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

failures=0
check() { # name, expected, actual
  if [ "$2" = "$3" ]; then
    echo "ok   $1"
  else
    echo "FAIL $1: expected '$2', got '$3'"
    failures=$((failures + 1))
  fi
}

unset -f dotnet
mkdir -p "$work/bin"
cat > "$work/bin/dotnet" <<'EOF'
#!/usr/bin/env bash
# dotnet build <folder> --configuration Release -warnaserror
set -euo pipefail
[ "$1 $3 $4" = "build --configuration Release" ]
out="$2/bin/Release/net10.0"
mkdir -p "$out/tab"
cp "$2/plugin.json" "$out/"
cp "$2/code.cs" "$out/Acme.dll"
echo page > "$out/tab/index.html"
EOF
chmod 755 "$work/bin/dotnet"

git init -q --bare "$work/origin.git"
git init -q -b master "$work/repo"
cd "$work/repo"
git config user.email test@example.invalid
git config user.name test
git config commit.gpgsign false
git config core.autocrlf false
git remote add origin "$work/origin.git"
echo 'bin/' > .gitignore

plugin() { # id, version, code; "bell" has its texts in two languages
  mkdir -p "dotnet/app-plugins/$1"
  local name="\"Acme $1\"" description='"Задачи"'
  if [ "$1" = bell ]; then
    name="{\"en\": \"Acme $1\", \"ru\": \"Акме $1\"}"
    description='{"en": "Tasks", "ru": "Задачи"}'
  fi
  echo "{\"id\": \"$1\", \"name\": $name, \"description\": $description, \"version\": \"$2\", \"api\": \"1.3\"}" > "dotnet/app-plugins/$1/plugin.json"
  echo "$3" > "dotnet/app-plugins/$1/code.cs"
}
save() { git add -A; git commit -q -m "$1"; }
run() { # arguments of the script; prints its result
  if PATH="$work/bin:$PATH" bash "$script" "$@" > "$work/out" 2>&1; then echo ok; else echo failed; fi
}
said() { grep -c -- "$1" "$work/out" || true; }
versions() { # what the catalog offers; each hash is compared with the package
  rm -rf "$work/catalog"
  git clone -q --branch app-plugins "$work/origin.git" "$work/catalog"
  "$python" - "$work/catalog" <<'EOF' | tr -d '\r'
import hashlib, json, pathlib, sys, zipfile
root = pathlib.Path(sys.argv[1])
index = json.loads((root / "index.json").read_text(encoding="utf-8"))
assert index["schema"] == 1
rows = []
for plugin in index["plugins"]:
    name, description = "Acme " + plugin["id"], "Задачи"
    if plugin["id"] == "bell":
        name, description = {"en": name, "ru": "Акме bell"}, {"en": "Tasks", "ru": description}
    assert (plugin["name"], plugin["description"]) == (name, description)
    for one in plugin["versions"]:
        data = (root / one["file"]).read_bytes()
        assert hashlib.sha256(data).hexdigest() == one["sha256"] and one["api"] == "1.3"
        with zipfile.ZipFile(root / one["file"]) as package:
            assert package.namelist() == ["Acme.dll", "plugin.json", "tab/index.html"]
            assert json.loads(package.read("plugin.json"))["version"] == one["version"]
            rows.append(f"{plugin['id']} {one['version']} {package.read('Acme.dll').decode().strip()}")
print(", ".join(rows))
EOF
}
commits() { git -C "$work/origin.git" rev-list --count app-plugins; }

plugin clock 1.0.0 one
echo '<Project />' > dotnet/app-plugins/Contracts.props
save first
echo more > readme
save second
check "a check without the branch passes" "ok" "$(run check HEAD^1)"

check "the first publish makes the branch" "ok" "$(run publish)"
check "the first version" "clock 1.0.0 one" "$(versions)"
check "the branch has only the catalog" "index.json packages/clock-1.0.0.zip" "$(git -C "$work/origin.git" ls-tree -r --name-only app-plugins | paste -sd' ')"
check "the branch has no history of master" "1" "$(commits)"
check "the working copy stays" "" "$(git status --porcelain)"
check "no worktree is left" "1" "$(git worktree list | wc -l | tr -d ' ')"

check "the same version again is not an error" "ok" "$(run publish)"
check "the same version again adds nothing" "1" "$(commits)"

echo again >> readme
save "another file"
check "an unchanged plugin needs no new version" "ok" "$(run check HEAD^1)"

plugin clock 1.0.0 two
save "a change without a version"
check "a changed plugin with a published version fails" "failed" "$(run check HEAD^1)"
check "the message asks for a version" "1" "$(said 'clock 1.0.0 is published already: raise')"
check "publish passes over it" "ok" "$(run publish)"
check "a published version never changes" "clock 1.0.0 one" "$(versions)"

plugin clock 1.1.0 two
plugin bell 0.1.0 ding
save "a new version and a new plugin"
check "a new version passes" "ok" "$(run check HEAD^1)"
check "the second publish" "ok" "$(run publish)"
check "the old version stays beside the new one" "clock 1.0.0 one, clock 1.1.0 two, bell 0.1.0 ding" "$(versions)"
check "one commit for all of them" "2" "$(commits)"

git rm -rq dotnet/app-plugins/bell
git commit -q -m "a plugin goes"
check "a deleted plugin needs no version" "ok" "$(run check HEAD^1)"

plugin clock 1.2.0 three
save third
git remote set-url origin "$work/nowhere.git"
check "a remote that does not answer does not stop a pull request" "ok" "$(run check HEAD^1)"
check "it is said" "1" "$(said '::warning::')"
check "publish fails then" "failed" "$(run publish)"
git remote set-url origin "$work/origin.git"
check "an unknown base fails" "failed" "$(run check no-such-commit)"

git clone -q --branch app-plugins "$work/origin.git" "$work/broken"
echo '{' > "$work/broken/index.json"
git -C "$work/broken" -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false commit -qam broken
git -C "$work/broken" push -q origin app-plugins
check "a broken index is not published over" "failed" "$(run publish)"
check "nothing is added to it" "3" "$(commits)"

[ "$failures" -eq 0 ] || { echo "$failures failure(s)"; exit 1; }
echo "app-plugins.sh: all passed"
