#!/usr/bin/env bash
set -euo pipefail

if [[ -f .env ]]; then
  set -a
  # shellcheck disable=SC1091
  source .env
  set +a
fi

if [[ -z "${EIGHTY80_CF_ACCOUNT_ID:-}" || -z "${EIGHTY80_CF_API_TOKEN:-}" ]]; then
  echo "Missing EIGHTY80_CF_ACCOUNT_ID or EIGHTY80_CF_API_TOKEN in .env." >&2
  echo "Populate both in .env and re-run ./scripts/run-live-eval.sh." >&2
  exit 1
fi

export EIGHTY80_RUN_LIVE_EVAL=1

dotnet test tests/Eighty80.IntegrationTests/Eighty80.IntegrationTests.csproj \
  --configuration Release \
  --filter "FullyQualifiedName~LiveDecisionEvalTests" \
  --logger "console;verbosity=detailed"
