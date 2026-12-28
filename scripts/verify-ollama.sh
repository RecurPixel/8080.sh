#!/usr/bin/env bash
set -euo pipefail

MODEL="${OLLAMA_MODEL:-qwen2.5:1.5b}"
APP_URL="${EIGHTY80_PUBLIC_URL:-http://localhost:8080}"
COMPOSE_FILE="docker-compose.selfhosted.yml"

echo "1. Starting SelfHosted stack with Ollama profile..."
docker compose -f "$COMPOSE_FILE" --profile ollama up -d

echo "2. Waiting for Ollama API..."
for i in $(seq 1 30); do
  if docker compose -f "$COMPOSE_FILE" exec -T ollama ollama list >/dev/null 2>&1; then
    break
  fi
  sleep 2
done

echo "3. Pulling model $MODEL..."
docker compose -f "$COMPOSE_FILE" exec -T ollama ollama pull "$MODEL"

echo "4. Creating temporary test endpoint (ai_provider=ollama)..."
CREATE_JSON=$(curl -fsS -X POST "${APP_URL}/api/v1/endpoints" \
  -H "Content-Type: application/json" \
  -d '{"slug":"ollama-smoke","preset":"stripe","ruleText":"Did a payment over $100 fail?","ruleMode":"ai"}')
EP_ID=$(echo "$CREATE_JSON" | python3 -c "import sys,json; print(json.load(sys.stdin)['id'])")
ING_TOK=$(echo "$CREATE_JSON" | python3 -c "import sys,json; print(json.load(sys.stdin)['ingestToken'])")
MNG_TOK=$(echo "$CREATE_JSON" | python3 -c "import sys,json; print(json.load(sys.stdin)['manageToken'])")

cleanup() {
  echo "Cleaning up temporary endpoint and stopping Ollama sidecar..."
  curl -fsS -X DELETE "${APP_URL}/api/v1/endpoints/${EP_ID}" -H "X-Manage-Token: ${MNG_TOK}" >/dev/null 2>&1 || true
  docker compose -f "$COMPOSE_FILE" --profile ollama stop ollama >/dev/null 2>&1 || true
}
trap cleanup EXIT

# Switch endpoint to ollama provider directly in DB for the smoke test
PG_CID=$(docker compose -f "$COMPOSE_FILE" ps -q postgres)
docker exec "$PG_CID" psql -U "${POSTGRES_USER:-eighty80}" -d "${POSTGRES_DB:-eighty80}" \
  -c "UPDATE endpoints SET ai_provider='ollama', ai_model='${MODEL}' WHERE id='${EP_ID}';" >/dev/null

echo "5. Sending Stripe webhook and waiting up to 20s for scored result..."
curl -fsS -X POST "${APP_URL}/in/${ING_TOK}" \
  -H "Content-Type: application/json" \
  -d '{"id":"evt_ollama_1","type":"invoice.payment_failed","livemode":true,"data":{"object":{"id":"in_1","status":"open","amount_due":25000,"currency":"usd"}}}' >/dev/null

for i in $(seq 1 20); do
  SCORE=$(docker exec "$PG_CID" psql -tA -U "${POSTGRES_USER:-eighty80}" -d "${POSTGRES_DB:-eighty80}" \
    -c "SELECT COALESCE(score::text, '') FROM events WHERE endpoint_id='${EP_ID}' LIMIT 1;")
  if [[ -n "$SCORE" ]]; then
    echo "SUCCESS: Ollama ($MODEL) scored webhook probability = $SCORE"
    exit 0
  fi
  sleep 1
done

echo "FAILED: Timed out waiting for Ollama score." >&2
exit 1
