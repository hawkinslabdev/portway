#!/usr/bin/env bash
# usage: record.sh [OUTPUT], needs the .NET SDK, Node and curl
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/../.." && pwd)
OUT=$(realpath -m "${1:-$ROOT/.github/images/portway.gif}")
CACHE=${PORTWAY_RECORD_DIR:-$HOME/.cache/portway-record}
export PORT=${PORTWAY_RECORD_PORT:-8080} WORK=$CACHE/work
export PORTWAY_SEED_PASSWORD=Recording-2026 PORTWAY_SEED_TOKEN=recording-token-0123456789abcdef

curl -s -o /dev/null "http://localhost:$PORT" && { echo "port $PORT is in use, set PORTWAY_RECORD_PORT" >&2; exit 1; }

rm -rf "$WORK"; mkdir -p "$WORK/frames"
dotnet publish "$ROOT/Source/PortwayApi" -c Release -o "$WORK/app" --nologo -v quiet
npm install --prefix "$CACHE" --no-audit --no-fund --silent playwright@1.66.1 ffmpeg-static@5.2.0
"$CACHE/node_modules/.bin/playwright" install chromium

cd "$WORK/app"
PORTWAY_HTTPS_ENABLED=true PORTWAY_ENCRYPTION_KEY=recording-key-0123456789abcdef \
  PORTWAY_PORT_API=$PORT PORTWAY_PORT_CONSOLE=$PORT ./PortwayApi > "$WORK/portway.log" 2>&1 &
trap 'kill %1 2>/dev/null' EXIT
for _ in $(seq 1 60); do curl -skf "https://localhost:$PORT/health/live" >/dev/null && break; sleep 0.5; done

cp "$ROOT/.github/images/record.mjs" "$CACHE/record.mjs"
node "$CACHE/record.mjs"

"$CACHE/node_modules/ffmpeg-static/ffmpeg" -y -v error -framerate 25 -i "$WORK/frames/%04d.png" \
  -vf "split[a][b];[a]palettegen=stats_mode=full[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle" "$OUT"
"$CACHE/node_modules/ffmpeg-static/ffmpeg" -y -v error -i "$WORK/still.png" -quality 92 "${OUT%.gif}.webp"
du -h "$OUT" "${OUT%.gif}.webp"
