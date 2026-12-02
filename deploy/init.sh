#!/usr/bin/env bash
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${DWA_ENV_FILE:-$dir/.env}"
domain="${1:-}"

if [ -z "$domain" ]; then
  echo "usage: init.sh <domain>" >&2
  exit 1
fi
if [ -e "$out" ]; then
  echo "refusing: $out already exists" >&2
  exit 1
fi

umask 077
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$tmp/jwt.key" 2>/dev/null
openssl pkey -in "$tmp/jwt.key" -pubout -out "$tmp/jwt.pub" 2>/dev/null
oneline() { awk '{printf "%s\\n", $0}' "$1" | sed 's/\\n$//'; }
opkey="$(openssl rand 32 | base64 | tr '+/' '-_' | tr -d '=\n')"
tls=""
[ "$domain" = "localhost" ] && tls="tls internal"

{
  echo "DWA_DOMAIN=$domain"
  echo "DWA_TLS=$tls"
  echo "DWA_VERSION=latest"
  echo "POSTGRES_PASSWORD=$(openssl rand -hex 24)"
  echo "POSTGRES_APP_PASSWORD=$(openssl rand -hex 24)"
  echo "Dotwire__Encryption__Keys__k1=$(openssl rand -base64 32)"
  echo "Auth__Keys__dwa=\"$(oneline "$tmp/jwt.pub")\""
  echo "Dwa__PrivateKeyPem=\"$(oneline "$tmp/jwt.key")\""
  echo "Dwa__OperatorKey=$opkey"
} > "$out"
chmod 600 "$out"

echo "Operator key (store it safely, it is shown only once):"
echo "  $opkey"
echo
echo "Next steps:"
echo "  1. Point the DNS A record for $domain at this host."
echo "  2. cd $dir && docker compose up -d"
echo "  3. npx @dotwire/agents create   (server https://$domain, the operator key above)"
