#!/usr/bin/env bash
set -euo pipefail

OUT_DIR="${BACKUP_DIR:-./backups}"
mkdir -p "$OUT_DIR"
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
DUMP_FILE="${1:-${OUT_DIR}/eighty80-${STAMP}.dump}"

PG_USER="${POSTGRES_USER:-eighty80}"
PG_DB="${POSTGRES_DB:-eighty80}"
PG_CONTAINER="${PG_CONTAINER-eighty80-postgres-1}"

if [[ -n "${PG_CONTAINER}" ]]; then
  docker exec -e PGPASSWORD="${POSTGRES_PASSWORD:-}" "$PG_CONTAINER" \
    pg_dump -Fc -U "$PG_USER" -d "$PG_DB" > "$DUMP_FILE"
else
  pg_dump -Fc -U "$PG_USER" -d "$PG_DB" > "$DUMP_FILE"
fi

if [[ ! -s "$DUMP_FILE" ]]; then
  echo "Backup failed: dump file is empty ($DUMP_FILE)" >&2
  exit 1
fi

echo "Backup written: $DUMP_FILE ($(stat -c%s "$DUMP_FILE") bytes)"
echo "REMINDER: Also back up EIGHTY80_MASTER_KEY and the DataProtection key ring (/app/keys)."
echo "          Encrypted HMAC secrets, BYOK API keys, and destination configs cannot be decrypted without EIGHTY80_MASTER_KEY."
