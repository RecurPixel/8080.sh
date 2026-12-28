#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "Usage: $0 <path-to-dump-file>" >&2
  exit 1
fi

DUMP_FILE="$1"
if [[ ! -s "$DUMP_FILE" ]]; then
  echo "Dump file not found or empty: $DUMP_FILE" >&2
  exit 1
fi

PG_USER="${POSTGRES_USER:-eighty80}"
PG_DB="${POSTGRES_DB:-eighty80}"
PG_CONTAINER="${PG_CONTAINER-eighty80-postgres-1}"

if [[ -n "${PG_CONTAINER}" ]]; then
  docker exec -i -e PGPASSWORD="${POSTGRES_PASSWORD:-}" "$PG_CONTAINER" \
    pg_restore --clean --if-exists --no-owner --no-privileges -U "$PG_USER" -d "$PG_DB" < "$DUMP_FILE"
else
  pg_restore --clean --if-exists --no-owner --no-privileges -U "$PG_USER" -d "$PG_DB" < "$DUMP_FILE"
fi

echo "Restore completed from $DUMP_FILE into database '$PG_DB'."
