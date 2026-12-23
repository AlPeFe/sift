#!/usr/bin/env bash
set -euo pipefail

# Sift Linux User Uninstaller (never touches your organized files)

XDG_CONFIG="${XDG_CONFIG_HOME:-$HOME/.config}"
XDG_DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
BIN_LINK="$HOME/.local/bin/sift"
LIB_DIR="$HOME/.local/lib/sift"
DATA_DIR="$XDG_DATA/sift"
CONFIG_DIR="$XDG_CONFIG/sift"
SYSTEMD_DIR="$XDG_CONFIG/systemd/user"

PURGE_CONFIG=0
if [[ "${1:-}" == "--purge-config" ]]; then
  PURGE_CONFIG=1
fi

if command -v systemctl >/dev/null 2>&1; then
  systemctl --user disable --now sift.path 2>/dev/null || true
  systemctl --user disable --now sift.service 2>/dev/null || true
fi

rm -f "$SYSTEMD_DIR/sift.path" "$SYSTEMD_DIR/sift.service"
if command -v systemctl >/dev/null 2>&1; then
  systemctl --user daemon-reload 2>/dev/null || true
fi

rm -f "$BIN_LINK"
rm -rf "$LIB_DIR" "$DATA_DIR"

if [[ "$PURGE_CONFIG" -eq 1 ]]; then
  rm -rf "$CONFIG_DIR"
  echo "Sift uninstalled completely (including $CONFIG_DIR)."
else
  echo "Sift uninstalled. Config kept at $CONFIG_DIR (use --purge-config to remove it)."
fi
