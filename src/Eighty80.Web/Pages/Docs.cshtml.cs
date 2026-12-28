using Eighty80.Domain.Enums;
using Eighty80.Infrastructure.Ingest;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class DocsModel : PageModel
{
    public sealed record DocEntry(
        string Key,
        string Label,
        string Title,
        string Summary,
        string HeaderSpec,
        string SigningSpec,
        string[] AllowlistPaths,
        string[] SampleRules,
        string SnippetLabel,
        string CurlExample);

    public static readonly DocEntry[] Sources =
    [
        new(
            "quickstart",
            "Quickstart",
            "Quickstart: Filter a webhook in 60 seconds",
            "Create an endpoint (anonymous 24h on Cloud, permanent on Self-Hosted), point your webhook sender at /in/{ingestToken}, and read matches from Slack, Discord, Webhook, or your private JSON Feed 1.1.",
            "POST /in/{ingestToken} · Content-Type: application/json · Max 256 KB (413 if larger)",
            "Optional HMAC verification runs on raw bytes before JsonDocument.Parse (MaxDepth = 16).",
            ["Configured per source preset; empty custom allowlist uses preset defaults."],
            [
                "Did a payment over $100 fail?",
                "Is this a production crash affecting customers?",
                "Does this issue report a leaked credential or security bug?"
            ],
            "Send a test webhook",
            """
            # 1. Create an endpoint (returns ingestToken, manageToken, feedToken once)
            curl -sS -X POST https://<host>/api/v1/endpoints \
              -H "Content-Type: application/json" \
              -d '{"preset":"stripe","ruleText":"Did a payment over $100 fail?"}'

            # 2. Send a sample event
            curl -i -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -d '{"id":"evt_1","type":"invoice.payment_failed","data":{"object":{"amount_due":25000,"status":"open"}}}'
            """),
        new(
            "stripe",
            "Stripe",
            "Stripe Webhooks",
            "Verified on raw bytes before JSON parsing. Accepts multiple v1= signatures so 7-day signing secret rotation never drops deliveries.",
            "Stripe-Signature: t=<unix>,v1=<hex>[,v1=<hex>...]",
            "{t}.{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 whsec_ secret (do NOT base64-decode) · 300s replay window",
            [.. PiiScrubber.GetDefaultAllowlist(SourcePreset.Stripe)],
            [
                "Did a payment over $100 fail?",
                "Was a high-value charge disputed or refunded?",
                "Did an annual enterprise subscription get canceled?"
            ],
            "Example signed Stripe request",
            """
            TS=$(date +%s)
            BODY='{"id":"evt_1Q9x","type":"invoice.payment_failed","livemode":true,"data":{"object":{"id":"in_1","status":"open","amount_due":25000,"currency":"usd"}}}'
            SIG=$(printf '%s.%s' "$TS" "$BODY" | openssl dgst -sha256 -hmac "$STRIPE_SECRET" -hex | awk '{print $2}')

            curl -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -H "Stripe-Signature: t=$TS,v1=$SIG" \
              -d "$BODY"
            """),
        new(
            "github",
            "GitHub",
            "GitHub Webhooks",
            "Signed ping events return 200 OK pong immediately without consuming quota or firing alerts. Dedupes on X-GitHub-Delivery.",
            "X-Hub-Signature-256: sha256=<hex> · X-GitHub-Delivery · X-GitHub-Event",
            "{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 secret",
            [.. PiiScrubber.GetDefaultAllowlist(SourcePreset.GitHub)],
            [
                "Does this issue report a leaked credential or security bug?",
                "Did a pull request modify auth, payments, or CI secrets?",
                "Was a force-push or release tagged on main?"
            ],
            "Example signed GitHub request",
            """
            BODY='{"action":"opened","repository":{"full_name":"acme/api"},"issue":{"title":"Leaked API key in config"}}'
            SIG=$(printf '%s' "$BODY" | openssl dgst -sha256 -hmac "$GITHUB_SECRET" -hex | awk '{print $2}')

            curl -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -H "X-GitHub-Event: issues" \
              -H "X-GitHub-Delivery: $(uuidgen)" \
              -H "X-Hub-Signature-256: sha256=$SIG" \
              -d "$BODY"
            """),
        new(
            "sentry",
            "Sentry",
            "Sentry Webhooks",
            "Sentry-Hook-Timestamp is intentionally excluded from the signing input per the Sentry spec. Dedupes on Request-ID.",
            "Sentry-Hook-Signature: <hex> · Request-ID",
            "{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 Client Secret",
            [.. PiiScrubber.GetDefaultAllowlist(SourcePreset.Sentry)],
            [
                "Is this a production crash affecting customers?",
                "Is this a database timeout or payment exception?",
                "Ignore ResizeObserver, hydration, and benign browser warnings."
            ],
            "Example signed Sentry request",
            """
            BODY='{"action":"created","data":{"issue":{"shortId":"PROD-482","title":"NpgsqlException: pool exhausted","level":"fatal","status":"unresolved"}}}'
            SIG=$(printf '%s' "$BODY" | openssl dgst -sha256 -hmac "$SENTRY_SECRET" -hex | awk '{print $2}')

            curl -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -H "Request-ID: req-demo-482" \
              -H "Sentry-Hook-Signature: $SIG" \
              -d "$BODY"
            """),
        new(
            "paddle",
            "Paddle v2",
            "Paddle v2 Webhooks",
            "Uses semicolon-delimited header pairs and a colon signing delimiter. Accepts multiple h1= values during secret rotation.",
            "Paddle-Signature: ts=<unix>;h1=<hex>[;h1=<hex>...]",
            "{ts}:{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 pdl_ntfset_ secret · 300s default skew",
            [.. PiiScrubber.GetDefaultAllowlist(SourcePreset.Paddle)],
            [
                "Did a paid subscription fail payment or cancel?",
                "Was a transaction marked past_due?",
                "Did an enterprise plan upgrade complete?"
            ],
            "Example signed Paddle v2 request",
            """
            TS=$(date +%s)
            BODY='{"event_id":"evt_01j8","event_type":"transaction.payment_failed","occurred_at":"2026-12-28T06:00:00Z","data":{"id":"txn_01","status":"past_due"}}'
            SIG=$(printf '%s:%s' "$TS" "$BODY" | openssl dgst -sha256 -hmac "$PADDLE_SECRET" -hex | awk '{print $2}')

            curl -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -H "Paddle-Signature: ts=$TS;h1=$SIG" \
              -d "$BODY"
            """),
        new(
            "stdwebhooks",
            "Standard Webhooks / Svix",
            "Standard Webhooks & Svix",
            "Supports both webhook-* and svix-* headers with space-delimited multi-v1 rotation. Dedupes on webhook-id / svix-id.",
            "webhook-signature / svix-signature: v1,<base64> · webhook-id · webhook-timestamp",
            "{msg_id}.{ts}.{rawBody} · HMAC-SHA256 Base64 · strip whsec_ prefix and Base64-decode secret · 300s window",
            [.. PiiScrubber.GetDefaultAllowlist(SourcePreset.StdWebhooks)],
            [
                "Did a payout or settlement job fail?",
                "Did an outbound delivery exhaust all retries?",
                "Is a tenant webhook endpoint suspended?"
            ],
            "Example Standard Webhooks request",
            """
            curl -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -H "webhook-id: msg_9812" \
              -H "webhook-timestamp: $(date +%s)" \
              -H "webhook-signature: v1,<base64_hmac>" \
              -d '{"type":"payout.updated","timestamp":"2026-12-28T06:00:00Z","data":{"id":"po_9812","status":"failed"}}'
            """),
        new(
            "notify",
            "RecurPixel.Notify",
            "RecurPixel.Notify v0.4 Webhooks",
            "Native interoperability with RecurPixel.Notify 0.4.0 dynamic channels (webhook, slack, discord, teams, telegram, googlechat, pagerduty, ntfy, pushover) and outbound HMAC signing.",
            "X-Notify-Signature: v1=<hex> · X-Notify-Timestamp · X-Notify-Delivery-Id",
            "{ts}.{rawBody} · HMAC-SHA256 lowercase hex · raw UTF-8 secret · 300s window",
            ["Full object extracted (no fixed preset allowlist) and scrubbed through all 4 PII stages."],
            [
                "Is this alert critical or targeting ops-pager?",
                "Did a background worker fail permanently?",
                "Ignore routine info and heartbeat notifications."
            ],
            "Example RecurPixel.Notify request",
            """
            TS=$(date +%s)
            BODY='{"type":"alert.triggered","severity":"critical","route":"ops-pager","service":"checkout-worker"}'
            SIG=$(printf '%s.%s' "$TS" "$BODY" | openssl dgst -sha256 -hmac "$NOTIFY_SECRET" -hex | awk '{print $2}')

            curl -X POST https://<host>/in/<ingest_token> \
              -H "Content-Type: application/json" \
              -H "X-Notify-Timestamp: $TS" \
              -H "X-Notify-Delivery-Id: $(uuidgen)" \
              -H "X-Notify-Signature: v1=$SIG" \
              -d "$BODY"
            """),
        new(
            "feed",
            "JSON Feed 1.1",
            "Private JSON Feed 1.1 & Export",
            "Consume forwarded, review, quarantined, or unscored events from any feed reader with weak ETags and 304 Not Modified support. Capped under 100 KB per response. Authenticated dashboards also expose JSON/CSV downloads.",
            "GET /feed/{feedToken}.json[?route=forwarded|review|quarantined|unscored|all][&since=<iso8601>] · GET /e/{id}/events/export?format=json|csv",
            "Content-Type: application/feed+json; charset=utf-8 · Cache-Control: private, must-revalidate · distinct weak ETag per filter · custom metadata under _x8080",
            ["_x8080.score", "_x8080.route", "_x8080.rule_version", "_x8080.source_label", "_x8080.received_at", "_x8080.ai_provider"],
            [
                "Subscribe without Slack/Discord credentials.",
                "Poll cheaply every minute using If-None-Match.",
                "Pull dropped events via ?route=quarantined or export JSON/CSV."
            ],
            "Fetch private JSON Feed & exports",
            """
            curl -i https://<host>/feed/<feed_token>.json

            # Filter by route and timestamp:
            curl -i "https://<host>/feed/<feed_token>.json?route=quarantined&since=2026-12-28T00:00:00Z"

            # Subsequent poll with weak ETag:
            curl -i -H 'If-None-Match: W/"<etag>"' https://<host>/feed/<feed_token>.json

            # Download JSON or CSV export (with endpoint session cookie):
            curl -OJ "https://<host>/e/<endpoint_id>/events/export?format=csv&route=all"
            """),
        new(
            "self-hosting",
            "Self-Hosting",
            "Self-Hosting with Docker + Ollama or Clef-Flash",
            "Run 8080.sh on a 512 MB–1 GB VPS with PostgreSQL 17 using the pre-built multi-arch image (ghcr.io/recurpixel/8080:latest) or local build. Runs as non-root UID 1654 with hex-tuned GC limits (DOTNET_GCHeapHardLimit=0xC800000 = 200 MiB) and encrypted on-disk DataProtection keys.",
            "EIGHTY80_EDITION=SelfHosted · EIGHTY80_MASTER_KEY=<32-byte base64> · EIGHTY80_PUBLIC_URL=https://<host>",
            "AI options: Clef-Flash (EIGHTY80_CF_ACCOUNT_ID + EIGHTY80_CF_API_TOKEN), TypeSafe Jev (EIGHTY80_JEV_API_KEY), OpenRouter/BYOK (EIGHTY80_OPENAI_API_KEY + EIGHTY80_OPENAI_BASE_URL), local Ollama (--profile ollama), or deterministic rules. Behind a reverse proxy, set EIGHTY80_TRUSTED_PROXY_NETWORKS and use deploy/Caddyfile (flush_interval -1 for SSE).",
            ["EIGHTY80_AUTO_MIGRATE=true (default)", "EIGHTY80_KEY_RING_PATH=/app/keys", "EIGHTY80_ALLOW_HTTP_DESTINATIONS=false", "EIGHTY80_ADMIN_EMAIL / EIGHTY80_ADMIN_PASSWORD"],
            [
                "Keep webhook payloads inside your own VPC.",
                "Use Ollama locally with zero outbound model calls.",
                "Back up Postgres + EIGHTY80_MASTER_KEY with ./scripts/backup-db.sh."
            ],
            "Launch, proxy, and back up",
            """
            # Pre-built multi-arch image (linux/amd64, linux/arm64):
            docker pull ghcr.io/recurpixel/8080:latest

            cp .env.example .env
            # Generate 32-byte master key: openssl rand -base64 32
            docker compose -f docker-compose.selfhosted.yml up -d

            # With optional local Ollama sidecar:
            docker compose -f docker-compose.selfhosted.yml --profile ollama up -d

            # Back up / restore Postgres (defaults to PG_CONTAINER=eighty80-postgres-1):
            ./scripts/backup-db.sh
            ./scripts/restore-db.sh backups/eighty80-<timestamp>.dump
            """)
    ];

    public string ActiveSource { get; private set; } = "quickstart";
    public DocEntry Current { get; private set; } = Sources[0];

    public void OnGet(string? source)
    {
        var key = string.IsNullOrWhiteSpace(source) ? "quickstart" : source.Trim().ToLowerInvariant();
        Current = Sources.FirstOrDefault(s => s.Key == key) ?? Sources[0];
        ActiveSource = Current.Key;
    }
}
