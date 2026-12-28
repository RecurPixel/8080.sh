#!/usr/bin/env bash
set -euo pipefail

if [[ -f .env ]]; then
  set -a
  # shellcheck disable=SC1091
  source .env
  set +a
fi

export EIGHTY80_RUN_LIVE_CHANNELS=1

dotnet test tests/Eighty80.IntegrationTests/Eighty80.IntegrationTests.csproj \
  --configuration Release \
  --filter "FullyQualifiedName~LiveChannelSendTests" \
  --logger "console;verbosity=detailed"
