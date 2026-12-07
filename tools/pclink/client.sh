#!/usr/bin/env bash
# Run client.py inside the pclink image (which has the websockets package).
#   tools/pclink/client.sh wss://192.168.1.138:8777/ /path/in.wav /path/out.wav [--fast] [--probe]
#   tools/pclink/client.sh wss://192.168.1.138:8777/ --text "תפתח את המכתב לעירייה" [/path/out.wav]
#   tools/pclink/client.sh wss://192.168.1.138:8777/ --tool is_document_open '{"path":"Desktop/Reading list.docx"}'
# Host paths for the WAVs are mounted; the output WAV lands next to the input.
# --tool runs one tool directly (no model/STT/TTS), prints result or "error: ..."; exit 0 result, 2 error, 3 unknown tool.
#   tools/pclink/client.sh wss://127.0.0.1:8777/ --reset      (clear the PC's conversation history; exit 0 reset_ok, 2 error)
# --text ... --no-tts asks the PC to skip speech synthesis (no reply WAV).
# --text is the test aid (PC needs allowTextTurns): no input WAV, hello carries the transcript.
# TLS: the link is wss:// with a self-signed certificate. Pass --insecure (no verification) or --pin <sha256 hex of the DER cert>.
# Token: SHAMASH_LINK_TOKEN from the environment, else from the repo .env (read here, never printed); --token <t> overrides.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(dirname "$(dirname "$here")")"
url="$1"; shift

# Pull the TLS/token flags out of the arguments wherever they are; the rest keeps its meaning.
rest=(); tlsargs=(); 
while [ "$#" -gt 0 ]; do
  case "$1" in
    --insecure) tlsargs+=(--insecure) ;;
    --pin) [ "$#" -ge 2 ] || { echo "--pin needs a sha256" >&2; exit 2; }; tlsargs+=(--pin "$2"); shift ;;
    --token) [ "$#" -ge 2 ] || { echo "--token needs a value" >&2; exit 2; }; SHAMASH_LINK_TOKEN="$2"; shift ;;
    *) rest+=("$1") ;;
  esac
  shift
done
set -- ${rest[@]+"${rest[@]}"}

if [ -z "${SHAMASH_LINK_TOKEN:-}" ] && [ -f "$repo/.env" ]; then
  line="$(grep -E '^[[:space:]]*SHAMASH_LINK_TOKEN=' "$repo/.env" | tail -n 1 || true)"
  if [ -n "$line" ]; then
    v="${line#*=}"; v="${v%$'\r'}"; v="${v#\"}"; v="${v%\"}"; v="${v#\'}"; v="${v%\'}"
    SHAMASH_LINK_TOKEN="$v"
  fi
fi
export SHAMASH_LINK_TOKEN="${SHAMASH_LINK_TOKEN:-}"

podman image exists localhost/shamash-pclink || podman build -t localhost/shamash-pclink -f "$here/Containerfile" "$here" >/dev/null
# -e NAME (no value) forwards the variable without putting it on any command line.
run=(podman run --rm --userns=keep-id --user "$(id -u):$(id -g)" --network host -e SHAMASH_LINK_TOKEN)

if [ "$#" -ge 1 ] && [[ "$1" == "--tool" ]]; then
  [ "$#" -ge 3 ] || { echo "--tool needs a name and a JSON input" >&2; exit 2; }
  exec "${run[@]}" -v "$here/client.py:/app/client.py:ro,Z" localhost/shamash-pclink \
    python -u /app/client.py "$url" ${tlsargs[@]+"${tlsargs[@]}"} --tool "$2" "$3"
fi
if [ "$#" -ge 1 ] && [[ "$1" == "--listen" ]]; then
  # The idle phone's role: wait for one `notify` and ack it (check.py expect_notify). Optional seconds.
  exec "${run[@]}" -v "$here/client.py:/app/client.py:ro,Z" localhost/shamash-pclink \
    python -u /app/client.py "$url" ${tlsargs[@]+"${tlsargs[@]}"} --listen ${2:+"$2"}
fi
if [ "$#" -ge 1 ] && [[ "$1" == "--reset" ]]; then
  exec "${run[@]}" -v "$here/client.py:/app/client.py:ro,Z" localhost/shamash-pclink \
    python -u /app/client.py "$url" ${tlsargs[@]+"${tlsargs[@]}"} --reset
fi
in=""; text=()
if [ "$#" -gt 0 ] && [[ "$1" == "--text" ]]; then
  [ "$#" -ge 2 ] || { echo "--text needs a value" >&2; exit 2; }
  text=(--text "$2"); shift 2
else
  in="$(realpath "$1")"; shift
fi
out=""
if [ "$#" -gt 0 ] && [[ "$1" != --* ]]; then out="$1"; shift; fi
indir="$(dirname "$in")"
[ -n "$in" ] || { indir="$(pwd)"; [ -z "$out" ] || indir="$(dirname "$(realpath "$out")")"; }
scheme="${url%%://*}"
args=("$scheme://host.containers.internal:${url##*:}")
[[ "$url" == "$scheme://127.0.0.1"* || "$url" == "$scheme://localhost"* ]] || args[0]="$url"
[ -n "$in" ] && args+=("/data/$(basename "$in")")
[ -n "$out" ] && args+=("/data/$(basename "$out")")
exec "${run[@]}" -v "$indir:/data:Z" -v "$here/client.py:/app/client.py:ro,Z" localhost/shamash-pclink \
  python -u /app/client.py "${args[@]}" ${tlsargs[@]+"${tlsargs[@]}"} ${text[@]+"${text[@]}"} "$@"
