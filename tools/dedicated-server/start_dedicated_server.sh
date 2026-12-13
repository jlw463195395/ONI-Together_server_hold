#!/usr/bin/env bash
# Linux watchdog for ONI Together Dedicated Server (OniMoono).
# Mirrors start_dedicated_server.ps1 for clean migration to Linux hosts (e.g. 8ka / cloud servers).
set -euo pipefail

SERVER_DIR="${ONI_SERVER_DIR:-}"
GAME_DIR="${ONI_GAME_DIR:-}"
MOONO_EXE="${ONI_MOONO_EXE:-}"
GC_MODE="${ONI_GC_MODE:-low-memory}"
HEARTBEAT_TIMEOUT_SEC="${ONI_HEARTBEAT_TIMEOUT_SEC:-90}"
STARTUP_GRACE_SEC="${ONI_STARTUP_GRACE_SEC:-180}"
INITIAL_BACKOFF_SEC="${ONI_INITIAL_BACKOFF_SEC:-5}"
MAX_BACKOFF_SEC="${ONI_MAX_BACKOFF_SEC:-300}"
STOP_GRACE_SEC="${ONI_STOP_GRACE_SEC:-45}"
EXTRA_ARGS=()

usage() {
  cat <<'EOF'
Usage: start_dedicated_server.sh --server-dir <dir> --game-dir <dir> [options] [-- <extra args>]
Options:
  --server-dir <dir>         Dedicated --run-home directory (required)
  --game-dir <dir>           ONI game installation directory (required)
  --moono-exe <path>         Path to OniMoono executable (auto-detected if omitted)
  --gc <mode>                GC mode passed to OniMoono (default: low-memory)
  --heartbeat-timeout <sec>  Restart if server_status.json stalls (default: 90, 0=off)
  --startup-grace <sec>      Grace window before heartbeat check (default: 180)
  --max-backoff <sec>        Max crash restart backoff (default: 300)
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --server-dir) SERVER_DIR="$2"; shift 2 ;;
    --game-dir) GAME_DIR="$2"; shift 2 ;;
    --moono-exe) MOONO_EXE="$2"; shift 2 ;;
    --gc) GC_MODE="$2"; shift 2 ;;
    --heartbeat-timeout) HEARTBEAT_TIMEOUT_SEC="$2"; shift 2 ;;
    --startup-grace) STARTUP_GRACE_SEC="$2"; shift 2 ;;
    --max-backoff) MAX_BACKOFF_SEC="$2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    --) shift; EXTRA_ARGS+=("$@"); break ;;
    *) EXTRA_ARGS+=("$1"); shift ;;
  esac
done

if [[ -z "$SERVER_DIR" || -z "$GAME_DIR" ]]; then
  usage
  exit 2
fi

SERVER_DIR="$(realpath -m "$SERVER_DIR")"
GAME_DIR="$(realpath -m "$GAME_DIR")"

if [[ -z "$MOONO_EXE" ]]; then
  for cand in "$GAME_DIR/OniMoono" "$SERVER_DIR/OniMoono" "$(dirname "$GAME_DIR")/OniMoono"; do
    if [[ -x "$cand" ]]; then
      MOONO_EXE="$cand"
      break
    fi
  done
fi

if [[ -z "$MOONO_EXE" || ! -x "$MOONO_EXE" ]]; then
  echo "[Watchdog] ERROR: OniMoono executable not found. Pass --moono-exe <path>." >&2
  exit 1
fi

mkdir -p "$SERVER_DIR/control" "$SERVER_DIR/logs"
CMD_FILE="$SERVER_DIR/control/cmd.txt"
STATUS_FILE="$SERVER_DIR/server_status.json"

STOP_REQUESTED=0
CHILD_PID=""

log() {
  printf '[%s] [Watchdog] %s\n' "$(date '+%Y-%m-%d %H:%M:%S')" "$*"
}

graceful_stop() {
  local pid="$1"
  if [[ -z "$pid" ]] || ! kill -0 "$pid" 2>/dev/null; then
    return 0
  fi
  log "Sending /stop via control channel '$CMD_FILE'..."
  printf '/stop\n' > "${CMD_FILE}.tmp" 2>/dev/null && mv -f "${CMD_FILE}.tmp" "$CMD_FILE" 2>/dev/null || true

  local waited=0
  while kill -0 "$pid" 2>/dev/null && (( waited < STOP_GRACE_SEC )); do
    sleep 1
    waited=$((waited + 1))
  done

  if kill -0 "$pid" 2>/dev/null; then
    log "PID $pid still alive after ${STOP_GRACE_SEC}s; sending SIGTERM."
    kill -TERM "$pid" 2>/dev/null || true
    sleep 5
    if kill -0 "$pid" 2>/dev/null; then
      log "PID $pid ignored SIGTERM; sending SIGKILL."
      kill -KILL "$pid" 2>/dev/null || true
    fi
  fi
}

on_signal() {
  log "Shutdown signal received."
  STOP_REQUESTED=1
  if [[ -n "$CHILD_PID" ]]; then
    graceful_stop "$CHILD_PID"
  fi
}

trap on_signal INT TERM

file_mtime() {
  stat -c %Y "$1" 2>/dev/null || stat -f %m "$1" 2>/dev/null || echo 0
}

BACKOFF="$INITIAL_BACKOFF_SEC"
log "Starting ONI Together Dedicated Server watchdog (server=$SERVER_DIR, game=$GAME_DIR)"

while (( STOP_REQUESTED == 0 )); do
  STAMP="$(date '+%Y%m%d_%H%M%S')"
  LOG_FILE="$SERVER_DIR/logs/moono_${STAMP}.log"
  STARTED_AT="$(date +%s)"

  export ONI_TOGETHER_DEDICATED=1
  export ONI_MOONO_DEDICATED=1
  export ONI_DEDICATED_RUN_HOME="$SERVER_DIR"

  log "Launching $MOONO_EXE -> logs/moono_${STAMP}.log"
  "$MOONO_EXE" \
    --dedicated-server \
    --run-home "$SERVER_DIR" \
    --game "$GAME_DIR" \
    --gc "$GC_MODE" \
    ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"} \
    > "$LOG_FILE" 2>&1 &
  CHILD_PID=$!
  log "Server started (PID=$CHILD_PID)."

  HANG_DETECTED=0
  while kill -0 "$CHILD_PID" 2>/dev/null; do
    if (( STOP_REQUESTED != 0 )); then
      graceful_stop "$CHILD_PID"
      break
    fi

    sleep 2
    NOW="$(date +%s)"
    UPTIME=$((NOW - STARTED_AT))

    if (( HEARTBEAT_TIMEOUT_SEC > 0 && UPTIME >= STARTUP_GRACE_SEC )); then
      if [[ -f "$STATUS_FILE" ]]; then
        MTIME="$(file_mtime "$STATUS_FILE")"
        AGE=$((NOW - MTIME))
        if (( AGE > HEARTBEAT_TIMEOUT_SEC )); then
          log "Heartbeat stale (${AGE}s > ${HEARTBEAT_TIMEOUT_SEC}s); restarting."
          HANG_DETECTED=1
          graceful_stop "$CHILD_PID"
          break
        fi
      else
        log "Heartbeat '$STATUS_FILE' missing after ${STARTUP_GRACE_SEC}s; restarting."
        HANG_DETECTED=1
        graceful_stop "$CHILD_PID"
        break
      fi
    fi
  done

  set +e
  wait "$CHILD_PID"
  EXIT_CODE=$?
  set -e
  CHILD_PID=""

  if (( STOP_REQUESTED != 0 )); then
    break
  fi

  RAN_SEC=$(( $(date +%s) - STARTED_AT ))
  if (( HANG_DETECTED == 0 && EXIT_CODE == 0 )) && [[ -f "$STATUS_FILE" ]] && (( $(file_mtime "$STATUS_FILE") >= STARTED_AT )) && grep -q '"state"[[:space:]]*:[[:space:]]*"stopped"' "$STATUS_FILE"; then
    log "Server stopped cleanly via /stop command. Watchdog exiting."
    break
  fi

  if (( RAN_SEC >= 120 )); then
    BACKOFF="$INITIAL_BACKOFF_SEC"
  fi

  log "Server exited unexpectedly (code=$EXIT_CODE, uptime=${RAN_SEC}s, hang=$HANG_DETECTED). Restarting in ${BACKOFF}s..."
  for (( i = 0; i < BACKOFF && STOP_REQUESTED == 0; i++ )); do
    sleep 1
  done
  BACKOFF=$(( BACKOFF * 2 ))
  if (( BACKOFF > MAX_BACKOFF_SEC )); then
    BACKOFF="$MAX_BACKOFF_SEC"
  fi
done

log "Watchdog terminated."
