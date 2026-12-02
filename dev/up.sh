#!/usr/bin/env bash
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
sec="$dir/.secrets"
mkdir -p "$sec"
chmod 700 "$sec"

if [ ! -f "$sec/.env" ]; then
  openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$sec/jwt.key" 2>/dev/null
  openssl rsa -in "$sec/jwt.key" -pubout -out "$sec/jwt.pub" 2>/dev/null
  chmod 600 "$sec/jwt.key"
  pem="$(awk '{printf "%s\\n", $0}' "$sec/jwt.pub")"
  umask 077
  {
    echo "POSTGRES_PASSWORD=$(openssl rand -hex 24)"
    echo "POSTGRES_APP_PASSWORD=$(openssl rand -hex 24)"
    echo "Dotwire__Encryption__Keys__k1=$(openssl rand -base64 32)"
    echo "Auth__Issuer=dwa-join"
    echo "Auth__Audience=dotwire"
    echo "Auth__Keys__dwa=\"${pem%\\n}\""
  } > "$sec/.env"
fi

docker compose -p dwa-dev -f "$dir/compose.yaml" --env-file "$sec/.env" up -d

for _ in $(seq 1 60); do
  if [ "$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:18080/healthz || true)" = "200" ]; then
    echo "export DWA_DEV_DOTWIRE=http://127.0.0.1:18080"
    echo "export DWA_DEV_KEY=$sec/jwt.key"
    exit 0
  fi
  sleep 2
done

docker compose -p dwa-dev -f "$dir/compose.yaml" --env-file "$sec/.env" logs --tail 100 dotwire >&2
exit 1
