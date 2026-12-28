# 8080.sh

Plain-English webhook filtering and reliable outbound delivery on .NET 10 and PostgreSQL 17, powered by `RecurPixel.Notify v0.4.0`.

Send noisy third-party webhooks to an ingest URL. `8080.sh` verifies the sender's HMAC signature on raw bytes before parsing, strips allowlisted fields and redacts PII, scores each event against a short rule, and delivers matching alerts (with retries, backoff, burst digests, and terminal auto-pause) or exposes them as a JSON Feed 1.1.

## Self-Hosted Quickstart

```bash
cp .env.example .env
# Set EIGHTY80_MASTER_KEY to a 32-byte base64 key, e.g.:
# openssl rand -base64 32
# Set POSTGRES_PASSWORD and EIGHTY80_ADMIN_EMAIL / EIGHTY80_ADMIN_PASSWORD in .env
docker compose -f docker-compose.selfhosted.yml up -d
```

The container runs as non-root UID `1654` on port `8080`, applies EF Core migrations automatically when `EIGHTY80_AUTO_MIGRATE=true`, and exposes:

To pull the pre-built multi-arch image (`linux/amd64`, `linux/arm64`) instead of building from source:

```bash
docker pull ghcr.io/recurpixel/8080:latest
```

- `/healthz` and `/readyz` — liveness and PostgreSQL readiness checks
- `/login` — single-admin local sign-in (`HttpOnly; SameSite=Strict` cookie)
- `/admin/endpoints` — create and manage local endpoints
- `/admin/notify` — `RecurPixel.Notify` delivery log dashboard (Admin-only)

To run a local Ollama model alongside the stack:

```bash
docker compose -f docker-compose.selfhosted.yml --profile ollama up -d
```

## Capabilities

### Inbound HMAC Presets (6)
Verified on raw bytes (`ArrayPool<byte>.Shared`, 256 KB limit, zero-LOH) with `CryptographicOperations.FixedTimeEquals` before JSON parsing:

- `stripe` — `Stripe-Signature` (`t=...,v1=...`, raw UTF-8 `whsec_`, 300s replay window)
- `github` — `X-Hub-Signature-256` (handles signed `X-GitHub-Event: ping`)
- `sentry` — `Sentry-Hook-Signature` (raw hex over body)
- `paddle` — `Paddle-Signature` (`ts=...;h1=...`, `{ts}:{rawBody}`)
- `stdwebhooks` — `webhook-signature` / `svix-signature` (Base64 `whsec_` secret)
- `notify` — `X-Notify-Signature` (`v1=<hex>`, `{ts}.{rawBody}`)

### Outbound Channels (9 + JSON Feed 1.1)
Registered dynamically via `RecurPixel.Notify v0.4.0` parameterless `Add*Channel()` overloads (no static credentials required):

- `webhook`, `slack`, `discord`, `teams`, `telegram`, `googlechat`, `pagerduty`, `ntfy`, `pushover`
- Plus `GET /feed/{feedToken}.json` (JSON Feed 1.1 with weak ETag / `304 Not Modified`, capped under 100 KB)

### Decision AI Providers (5)
Pure `HttpClient` + `System.Text.Json` adapters (zero vendor SDKs):

- `clef_flash` — Cloudflare Clef Flash (`noul` binary probability, 2s timeout)
- `jev` — TypeSafe System One (3s timeout)
- `openai_compat` — BYOK `/chat/completions` with strict `json_schema` and SSRF guard in `Cloud` mode (5s timeout)
- `ollama` — local `/api/chat` (available in `SelfHosted` only, hard-disabled in `Cloud`, 15s timeout)
- `rules` — deterministic dot-path evaluator (`==`, `!=`, `>`, `>=`, `<`, `<=`, `contains`, 0 ms)

## Editions (`EIGHTY80_EDITION`)

| Capability | `Cloud` | `SelfHosted` |
|---|---|---|
| Anonymous endpoints | 24h TTL (`#token` cookie exchange) | No expiry |
| Monthly quota | Atomic Postgres UPSERT (`account_usage_monthly`) | Unlimited |
| Billing | Paddle v2 webhook (`POST /api/v1/billing/paddle/webhook`) | Disabled (`404`) |
| Admin auth | External / role policy | Local `/login` + cookie |
| DataProtection keys | PostgreSQL (`DataProtectionKeys`) | FileSystem (`/app/keys`, encrypted with master key) |
| Auto-migrate on boot | `false` default | `true` default |
| Local `ollama` provider | Disabled | Enabled |

## Local Development

Zero Node.js or npm toolchain is required. Tailwind CSS v4 uses the standalone Debian/glibc CLI cached in `.tools/tailwindcss`.

```bash
./scripts/build-css.sh
dotnet restore Eighty80.sln
dotnet build Eighty80.sln --configuration Release --no-restore
dotnet test tests/Eighty80.UnitTests/Eighty80.UnitTests.csproj --configuration Release --no-build
dotnet test tests/Eighty80.IntegrationTests/Eighty80.IntegrationTests.csproj --configuration Release --no-build
```

Integration tests start an ephemeral `postgres:17-alpine` container via Testcontainers and require Docker.

## Architecture Notes

- **Solution**: `Eighty80.Domain` → `Eighty80.Application` → `Eighty80.Infrastructure` → `Eighty80.Web`
- **Encryption**: AES-256-GCM (`EIGHTY80_MASTER_KEY`) with key-ring version byte and row-bound AAD (`{table}:{rowId}:{column}`)
- **Outbox**: Short-transaction `FOR UPDATE SKIP LOCKED` claims with no DB locks held across HTTP I/O; decrypted at dispatch time
- **Storage**: Range-partitioned `event_payloads` table rolled forward daily (`today..today+3d`) via Quartz.NET `RAMJobStore`
- **UI**: Razor Pages, vendored `htmx 2.0.11`, self-hosted IBM Plex Sans/Mono WOFF2, strict CSP nonces (zero `unsafe-inline`), pure server-rendered inline SVG analytics
- **GC tuning**: `DOTNET_gcServer=0`, `DOTNET_GCConserveMemory=5`, `DOTNET_GCHeapHardLimit=0xC800000` (200 MiB — .NET parses GC heap env vars as hexadecimal)

## License

8080.sh is distributed under the **Functional Source License, Version 1.1, Apache 2.0 Future License (`FSL-1.1-Apache-2.0`)**.

- **Source-available**: free to inspect, modify, and self-host for internal or personal use forever.
- **No competing hosted SaaS**: you may not offer 8080.sh as a competing managed/hosted commercial product.
- **Converts to Apache 2.0**: each release converts automatically to the Apache License, Version 2.0 two years after publication.

See [LICENSE](LICENSE) for details.
