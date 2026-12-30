#!/bin/sh
# The takt service in the foreground. The node is not joined yet: e2e/run.py runs `takt node join`,
# and the running service picks the join up without a restart.
set -eu

# Register a minimal CLI plugin descriptor for `opencode` (no agent binary) so `send_file()` in e2e/run.py
# recognizes the stub `opencode-0000e2e0` session as holder-backed before downloading its attachment.
plugins_dir="$HOME/.takt/app-plugins"
ver_dir="$plugins_dir/cli-opencode/versions/0.0.0"
mkdir -p "$ver_dir"
if [ ! -f "$plugins_dir/plugins.json" ]; then
  printf '{"plugins":{"cli-opencode":{"folder":"0.0.0","version":"0.0.0","enabled":true,"rights":["cli"]}}}\n' > "$plugins_dir/plugins.json"
fi
if [ ! -f "$ver_dir/plugin.json" ]; then
  printf '{"id":"cli-opencode","version":"0.0.0","cli":{"id":"opencode","name":"opencode","abbr":"OC","capabilities":{"session":true}}}\n' > "$ver_dir/plugin.json"
fi

cd /work/webshop
exec takt up --foreground
