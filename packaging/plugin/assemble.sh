#!/usr/bin/env bash
# Assembles the plugin that Claude Code installs: the skills and manifest from plugin/, plus the
# server for every system and the MCP configuration that starts it.
#
# Usage: packaging/plugin/assemble.sh BIN_DIR OUT_DIR
#   BIN_DIR  Folder with one subfolder per runtime identifier, each with the published executable,
#            for example BIN_DIR/linux-x64/gemini-sidekick and BIN_DIR/win-x64/gemini-sidekick.exe.
#   OUT_DIR  Folder to create with the assembled plugin.
set -euo pipefail

bins=$(cd "$1" && pwd)
out=$2
root=$(cd "$(dirname "$0")/../.." && pwd)

rm -rf "$out"
mkdir -p "$out/server"
cp -R "$root/plugin/." "$out/"

for rid in linux-x64 linux-arm64 osx-x64 osx-arm64; do
  mkdir -p "$out/server/$rid"
  cp "$bins/$rid/gemini-sidekick" "$out/server/$rid/gemini-sidekick"
  chmod +x "$out/server/$rid/gemini-sidekick"
done

# Windows starts the x64 executable on both processors: Windows on arm64 runs x64 programs, and the
# MCP configuration can name only one file.
cp "$bins/win-x64/gemini-sidekick.exe" "$out/server/gemini-sidekick.exe"

cp "$root/packaging/plugin/gemini-sidekick" "$out/server/gemini-sidekick"
chmod +x "$out/server/gemini-sidekick"

cat > "$out/.mcp.json" <<'JSON'
{
  "mcpServers": {
    "gemini": {
      "command": "${CLAUDE_PLUGIN_ROOT}/server/gemini-sidekick",
      "args": []
    }
  }
}
JSON

# The plugin directory refuses a plugin file of 5 MiB or more.
large=$(find "$out" -type f -size +5119k)
if [ -n "$large" ]; then
  echo "These files are too large for the plugin directory:" >&2
  echo "$large" >&2
  exit 1
fi

find "$out" -type f -exec ls -l {} + | awk '{ print $5, $NF }'
