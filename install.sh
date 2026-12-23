#!/usr/bin/env bash
set -euo pipefail

# Sift Linux User Installer (zero sudo, XDG-compliant)
# Installs NativeAOT binary + stripped ONNX models + config + systemd.path (0.0 MB idle).

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
XDG_CONFIG="${XDG_CONFIG_HOME:-$HOME/.config}"
XDG_DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
BIN_DIR="$HOME/.local/bin"
LIB_DIR="$HOME/.local/lib/sift"
MODELS_DST="$XDG_DATA/sift/models"
CONFIG_DIR="$XDG_CONFIG/sift"
CONFIG_FILE="$CONFIG_DIR/config.json"

WATCH_DIRS=()
DEST_ROOT=""
SERVICE_MODE="zero-idle"
INSTALL_SERVICE=1
ENABLE_SERVICE=0
IDLE_EXIT=30
FORCE_CONFIG=0

usage() {
  cat <<EOF
Usage: ./install.sh [options]

Options:
  --watch <dir>         Folder to watch (repeatable; default: ~/Descargas or ~/Downloads)
  --dest <dir>          Folder where the category folders are created and files are sent
                        (default: inside each watched folder)
  --persistent          Install persistent systemd service (~20 MB idle) instead of systemd.path (0 MB idle)
  --exit-after-idle <s> Idle seconds before auto-exit in zero-idle mode (default: 30)
  --no-service          Install binary, models & config only (skip systemd unit generation)
  --enable              Automatically run systemctl --user enable --now after installing units
  --force-config        Overwrite existing $CONFIG_FILE
  -h, --help            Show this help
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --watch)
      [[ $# -ge 2 ]] || { echo "Error: --watch requires a directory argument" >&2; exit 1; }
      WATCH_DIRS+=("$2"); shift 2 ;;
    --dest)
      [[ $# -ge 2 && -n "$2" ]] || { echo "Error: --dest requires a directory argument" >&2; exit 1; }
      DEST_ROOT="$2"; shift 2 ;;
    --persistent)
      SERVICE_MODE="persistent"; shift ;;
    --exit-after-idle)
      [[ $# -ge 2 ]] || { echo "Error: --exit-after-idle requires a positive integer" >&2; exit 1; }
      [[ "$2" =~ ^[1-9][0-9]*$ ]] || { echo "Error: --exit-after-idle must be a positive integer, got '$2'" >&2; exit 1; }
      IDLE_EXIT="$2"; shift 2 ;;
    --no-service)
      INSTALL_SERVICE=0; shift ;;
    --enable)
      ENABLE_SERVICE=1; shift ;;
    --force-config)
      FORCE_CONFIG=1; shift ;;
    -h|--help)
      usage; exit 0 ;;
    *)
      echo "Unknown option: $1" >&2; usage; exit 1 ;;
  esac
done

# 1. Build NativeAOT binary if dist/sift is not already built
if [[ ! -x "$SCRIPT_DIR/dist/sift" ]]; then
  echo "==> dist/sift not found; building .NET 11 NativeAOT release..."
  DOTNET_BIN="${DOTNET_BIN:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
  if [[ ! -x "$DOTNET_BIN" ]]; then
    echo "Error: .NET 11 SDK not found. Install it or place prebuilt binary in dist/sift." >&2
    exit 1
  fi
  "$DOTNET_BIN" publish "$SCRIPT_DIR/src/Sift.Cli/Sift.Cli.csproj" \
    -c Release -r linux-x64 \
    -p:PublishAot=true -p:StripSymbols=true -p:DebugType=None -p:OptimizationPreference=Speed \
    -o "$SCRIPT_DIR/dist"
  rm -f "$SCRIPT_DIR/dist/sift.dbg"
fi

# 2. Download stripped ONNX models from Hugging Face if not present locally
HF_MODELS_BASE="${SIFT_HF_MODELS_URL:-https://huggingface.co/polaper/sift-onnx-models/resolve/main}"
if [[ ! -f "$SCRIPT_DIR/models/anime_real.onnx" ]]; then
  echo "==> Downloading stripped ONNX models from $HF_MODELS_BASE ..."
  mkdir -p "$SCRIPT_DIR/models"
  for mf in manifest.json anime_real.onnx anime_cls.onnx anime_rating.onnx nsfw_general.onnx; do
    if [[ ! -f "$SCRIPT_DIR/models/$mf" ]]; then
      curl -fsSL "$HF_MODELS_BASE/$mf" -o "$SCRIPT_DIR/models/$mf.part"
      mv "$SCRIPT_DIR/models/$mf.part" "$SCRIPT_DIR/models/$mf"
    fi
  done
fi

# 3. Install binary + native shared libraries to ~/.local/lib/sift and symlink ~/.local/bin/sift
echo "==> Installing binary and native libraries to $LIB_DIR"
mkdir -p "$LIB_DIR" "$BIN_DIR"
install -m 755 "$SCRIPT_DIR/dist/sift" "$LIB_DIR/sift"
for so in "$SCRIPT_DIR"/dist/*.so; do
  [[ -e "$so" ]] && install -m 755 "$so" "$LIB_DIR/$(basename "$so")"
done
ln -sfn "$LIB_DIR/sift" "$BIN_DIR/sift"

# 4. Install stripped ONNX models to ~/.local/share/sift/models
echo "==> Installing stripped ONNX models to $MODELS_DST"
mkdir -p "$MODELS_DST"
for f in "$SCRIPT_DIR"/models/*.onnx "$SCRIPT_DIR/models/manifest.json"; do
  [[ -e "$f" ]] && install -m 644 "$f" "$MODELS_DST/$(basename "$f")"
done

# 5. Resolve default watch directories
if [[ ${#WATCH_DIRS[@]} -eq 0 ]]; then
  if [[ -d "$HOME/Descargas" ]]; then
    WATCH_DIRS+=("$HOME/Descargas")
  elif [[ -d "$HOME/Downloads" ]]; then
    WATCH_DIRS+=("$HOME/Downloads")
  else
    mkdir -p "$HOME/Downloads"
    WATCH_DIRS+=("$HOME/Downloads")
  fi
fi

# 6. Write XDG config with strict 0700/0600 permissions (preserve existing unless --force-config)
mkdir -p "$CONFIG_DIR"
chmod 700 "$CONFIG_DIR"
if [[ ! -f "$CONFIG_FILE" || "$FORCE_CONFIG" -eq 1 ]]; then
  echo "==> Writing config to $CONFIG_FILE"
  TEMPLATE="$SCRIPT_DIR/sift.config.json"
  [[ ! -f "$TEMPLATE" ]] && TEMPLATE="$SCRIPT_DIR/config.example.json"

  python3 - "$TEMPLATE" "$CONFIG_FILE" "$MODELS_DST" "$DEST_ROOT" "${WATCH_DIRS[@]}" <<'PY'
import json, os, sys
template_path, out_path, models_dir, dest_root, *watch_dirs = sys.argv[1:]
cfg = json.loads(open(template_path, encoding="utf-8").read())
cfg["modelsDirectory"] = models_dir
if dest_root:
    cfg["destinationRoot"] = os.path.abspath(os.path.expanduser(dest_root))
# No per-folder destination, so destinationRoot applies to every watched folder
cfg["watchTargets"] = [{"source": os.path.abspath(os.path.expanduser(d))} for d in watch_dirs]
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(cfg, f, indent=2, ensure_ascii=False)
    f.write("\n")
PY
  chmod 600 "$CONFIG_FILE"
else
  echo "==> Keeping existing config at $CONFIG_FILE (pass --force-config to overwrite)"
  if [[ -n "$DEST_ROOT" ]]; then
    echo "    Warning: --dest was NOT applied. Set \"destinationRoot\" in that file, or rerun with --force-config." >&2
  fi
fi

# 7. Generate systemd --user units
if [[ "$INSTALL_SERVICE" -eq 1 ]]; then
  echo "==> Generating systemd --user unit(s) (mode: $SERVICE_MODE)"
  SVC_ARGS=(install-service --config "$CONFIG_FILE" --exit-after-idle "$IDLE_EXIT")
  if [[ "$SERVICE_MODE" == "persistent" ]]; then
    SVC_ARGS+=(--persistent)
  else
    SVC_ARGS+=(--zero-idle)
  fi
  "$LIB_DIR/sift" "${SVC_ARGS[@]}"

  if [[ "$ENABLE_SERVICE" -eq 1 ]] && command -v systemctl >/dev/null 2>&1; then
    systemctl --user daemon-reload
    if [[ "$SERVICE_MODE" == "persistent" ]]; then
      systemctl --user disable --now sift.path 2>/dev/null || true
      systemctl --user enable --now sift.service
    else
      systemctl --user disable --now sift.service 2>/dev/null || true
      systemctl --user enable --now sift.path
    fi
    echo "==> systemd --user unit enabled and started!"
  fi
fi

echo ""
echo "Sift installed successfully!"
echo "  Binary : $BIN_DIR/sift -> $LIB_DIR/sift"
echo "  Models : $MODELS_DST"
echo "  Config : $CONFIG_FILE"
if [[ ":$PATH:" != *":$BIN_DIR:"* ]]; then
  echo "  Note   : Add '$BIN_DIR' to your PATH to run 'sift' from any shell."
fi
if [[ "$INSTALL_SERVICE" -eq 1 && "$ENABLE_SERVICE" -eq 0 ]]; then
  if [[ "$SERVICE_MODE" == "persistent" ]]; then
    echo "  Enable : systemctl --user daemon-reload && systemctl --user enable --now sift.service"
  else
    echo "  Enable : systemctl --user daemon-reload && systemctl --user enable --now sift.path"
  fi
fi
