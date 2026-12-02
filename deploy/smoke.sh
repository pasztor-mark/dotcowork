#!/usr/bin/env bash
set -uo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$dir/.." && pwd)"
base="https://localhost"
fails=0

port_busy() {
  if command -v ss >/dev/null 2>&1; then
    ss -ltn 2>/dev/null | awk -v p=":$1" '$4 ~ p"$" { found = 1 } END { exit !found }'
  elif command -v lsof >/dev/null 2>&1; then
    lsof -nP -iTCP:"$1" -sTCP:LISTEN >/dev/null 2>&1
  else
    (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null
  fi
}

for p in 80 443; do
  if port_busy "$p"; then
    echo "FAIL: port $p is already in use on this host; free it and rerun" >&2
    exit 1
  fi
done

if ! docker image inspect dw-agents-join:dev >/dev/null 2>&1; then
  docker build -f "$root/src/Dwa.Join/Dockerfile" -t dw-agents-join:dev "$root" || exit 1
fi

tmp="$(mktemp -d)"
envf="$tmp/.env"
export JOIN_IMAGE=dw-agents-join:dev
dc() { docker compose -p dwa-smoke -f "$dir/compose.yaml" --env-file "$envf" "$@"; }

cleanup() {
  [ -n "${sse_pid:-}" ] && kill "$sse_pid" 2>/dev/null
  dc down -v --remove-orphans >/dev/null 2>&1
  rm -rf "$tmp"
}
trap cleanup EXIT

check() {
  if [ "$2" = "$3" ]; then echo "PASS $1"; else echo "FAIL $1 (expected $3, got $2)"; fails=$((fails + 1)); fi
}

code() { curl -sk -o /dev/null -w '%{http_code}' --max-time 10 "$@"; }
b64u() { base64 | tr '+/' '-_' | tr -d '=\n'; }
verifier() { printf '%s' "$1" | b64u_dec | openssl dgst -sha256 -binary | b64u; }
b64u_dec() { local s; s="$(cat | tr '_-' '/+')"; while [ $(( ${#s} % 4 )) -ne 0 ]; do s="$s="; done; printf '%s' "$s" | openssl base64 -d -A; }
field() { sed -n "s/.*\"$1\":\"\\([^\"]*\\)\".*/\\1/p"; }

DWA_ENV_FILE="$envf" bash "$dir/init.sh" localhost >/dev/null 2>&1
opkey="$(sed -n 's/^Dwa__OperatorKey=//p' "$envf" 2>/dev/null)"

up=0
if dc up -d; then
  for _ in $(seq 1 90); do
    [ "$(code -X POST "$base/v1/rooms")" = "401" ] && { up=1; break; }
    sleep 2
  done
fi
[ "$up" = 1 ] || { echo "stack did not come up"; dc logs --tail 50 2>/dev/null; }

check "admin route hidden" "$(code "$base/admin/retention")" 404
check "hub route hidden" "$(code "$base/hub/rooms")" 404
check "participants route hidden" "$(code "$base/rooms/$(uuidgen | tr 'A-Z' 'a-z')/participants")" 404
check "unknown /v1 route" "$(code "$base/v1/nope")" 404
check "healthz hidden" "$(code "$base/healthz")" 404
check "create room without auth" "$(code -X POST "$base/v1/rooms" -H 'Content-Type: application/json' -d '{}')" 401

room="$(uuidgen | tr 'A-Z' 'a-z')"
link="$(openssl rand 32 | b64u)"
pw="$(openssl rand 32 | b64u)"
body="{\"roomId\":\"$room\",\"name\":\"smoke\",\"linkVerifier\":\"$(verifier "$link")\",\"pwVerifier\":\"$(verifier "$pw")\"}"
check "create room with operator key" "$(code -X POST "$base/v1/rooms" -H "Authorization: Bearer $opkey" -H 'Content-Type: application/json' -d "$body")" 201

secret="$(curl -sk --max-time 10 -X POST "$base/v1/rooms/$room/join" -H 'Content-Type: application/json' -d "{\"linkAuth\":\"$link\",\"pwAuth\":\"$pw\",\"name\":\"smoke\"}" | field memberSecret)"
token="$(curl -sk --max-time 10 -X POST "$base/v1/rooms/$room/sessions" -H 'Content-Type: application/json' -d "{\"name\":\"smoke\",\"memberSecret\":\"$secret\"}" | field token)"
check "join and session return a token" "$([ -n "$token" ] && echo yes || echo no)" yes

msg="smoke-$(openssl rand -hex 8)"
curl -skN --max-time 15 -H "Authorization: Bearer $token" "$base/rooms/$room/events" > "$tmp/sse" 2>/dev/null &
sse_pid=$!
sleep 1
check "post message" "$(code -X POST "$base/rooms/$room/messages" -H "Authorization: Bearer $token" -H 'Content-Type: application/json' -d "{\"content\":\"$msg\"}")" 202
got=no
for _ in $(seq 1 30); do
  grep -qF -- "$msg" "$tmp/sse" 2>/dev/null && { got=yes; break; }
  sleep 0.1
done
check "SSE delivers message within 3s" "$got" yes

if [ "$fails" -eq 0 ]; then echo "ALL PASS"; else echo "$fails check(s) FAILED"; exit 1; fi
