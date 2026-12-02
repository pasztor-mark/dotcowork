#!/usr/bin/env bash
set -euo pipefail
dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
docker compose -p dwa-dev -f "$dir/compose.yaml" --env-file "$dir/.secrets/.env" down -v
