namespace Eighty80.Web.Copy;

public sealed record CopyExampleRow(string EventSummary, float Score, string Route, string Reason);

public sealed record CopyExampleTab(
    string Id,
    string Label,
    string SourcePreset,
    string Rule,
    string SamplePayloadJson,
    CopyExampleRow[] Rows);

public sealed record CopyFaqItem(string Question, string Answer);

public sealed record CopyPresetSample(
    string Key,
    string SourcePreset,
    string Label,
    string PlainEnglishRule,
    string DeterministicRule,
    string PayloadJson);

public sealed record CopyArchitectureCard(string Title, string Body, string Meta);

public sealed record CopyPricingTier(string Name, string Price, string Quota, string Note, string[] Bullets, bool Highlighted);

/// <summary>
/// Centralized UI copy deck (v2). Loaded by Razor Pages so wording changes do not touch templates.
/// </summary>
public static class CopyDeck
{
    public const string BrandName = "8080.sh";
    public const string Tagline = "Plain-English webhook filter & router";

    // Hero
    public const string HeroHeadline = "Plain-English alert filter for noisy webhooks.";
    public const string HeroSubhead =
        "Point Stripe, Sentry, GitHub, Paddle, or any webhook source at 8080.sh. " +
        "We verify raw-byte HMAC signatures, scrub secrets and PII, score every event against one plain-English question, " +
        "and keep dropped events for 48 hours so nothing disappears silently.";
    public const string HeroPrimaryCta = "Create a free endpoint";
    public const string HeroSecondaryCta = "Try the playground";
    public const string HeroFootnote = "No signup. Temporary endpoints last 24 hours. Self-host free with Docker.";
    public const string HeroFootnoteSelfHosted = "Self-hosted mode. Permanent endpoints with unlimited local events.";

    // Playground
    public const string PlaygroundTitle = "Test a rule on real webhook shapes";
    public const string PlaygroundSubtitle = "Three columns. No account required. Every request scrubs secrets and PII before scoring.";
    public const string PlaygroundStep1 = "1. Pick an event";
    public const string PlaygroundStep2 = "2. Say what matters";
    public const string PlaygroundStep3 = "3. See what happens";
    public const string PlaygroundRunButton = "Score payload";
    public const string PlaygroundCreateButton = "Create 24h endpoint with this rule";
    public const string PlaygroundCreateButtonSelfHosted = "Create endpoint with this rule";

    public static readonly CopyPresetSample[] PlaygroundPresets =
    [
        new(
            "stripe-declined",
            "stripe",
            "Stripe: declined $250",
            "Did a payment over $100 fail?",
            "type == invoice.payment_failed && data.object.amount_due >= 10000",
            """
            {
              "id": "evt_1Q9xK2LkdIwHu7ix",
              "type": "invoice.payment_failed",
              "livemode": true,
              "data": {
                "object": {
                  "id": "in_1Q9xK2LkdIwHu7ix",
                  "status": "open",
                  "amount_due": 25000,
                  "currency": "usd",
                  "customer_email": "billing@acme.example"
                }
              }
            }
            """),
        new(
            "stripe-small",
            "stripe",
            "Stripe: $19 charge",
            "Did a payment over $100 fail?",
            "type == invoice.payment_failed && data.object.amount_due >= 10000",
            """
            {
              "id": "evt_1Q9xK2Small19Usd",
              "type": "charge.succeeded",
              "livemode": true,
              "data": {
                "object": {
                  "id": "ch_1Q9xK2Small19Usd",
                  "status": "succeeded",
                  "amount": 1900,
                  "currency": "usd",
                  "customer_email": "reader@example.org"
                }
              }
            }
            """),
        new(
            "sentry-crash",
            "sentry",
            "Sentry: checkout crash",
            "Is this a production crash affecting customers?",
            "data.issue.level == fatal",
            """
            {
              "action": "created",
              "data": {
                "issue": {
                  "shortId": "PROD-482",
                  "title": "NpgsqlException: connection pool exhausted during checkout",
                  "culprit": "PaymentsController.ChargeAsync",
                  "level": "fatal",
                  "status": "unresolved"
                }
              }
            }
            """),
        new(
            "sentry-resize",
            "sentry",
            "Sentry: ResizeObserver",
            "Is this a production crash affecting customers?",
            "data.issue.level == fatal",
            """
            {
              "action": "created",
              "data": {
                "issue": {
                  "shortId": "WEB-914",
                  "title": "ResizeObserver loop limit exceeded",
                  "culprit": "window.onerror",
                  "level": "warning",
                  "status": "unresolved"
                }
              }
            }
            """),
        new(
            "github-secret",
            "github",
            "GitHub: leaked secret",
            "Does this issue report a leaked credential or security bug?",
            "issue.title contains Leaked",
            """
            {
              "action": "opened",
              "repository": { "full_name": "acme/payments-api" },
              "sender": { "login": "sec-scanner[bot]" },
              "ref": "refs/heads/main",
              "issue": { "title": "Leaked API key sk-live-9x8a7b6c5d4e3f2a in checkout config" }
            }
            """),
        new(
            "github-feature",
            "github",
            "GitHub: feature request",
            "Does this issue report a leaked credential or security bug?",
            "issue.title contains Leaked",
            """
            {
              "action": "opened",
              "repository": { "full_name": "acme/docs-site" },
              "sender": { "login": "community-user" },
              "ref": "refs/heads/main",
              "issue": { "title": "Feature request: add dark mode toggle to documentation" }
            }
            """)
    ];

    // Interactive Use-Case Showcase (Illustrative sample)
    public const string ExamplesTitle = "See how four noisy streams get triaged";
    public const string ExamplesDisclaimer = "Illustrative sample, not measured results.";

    public static readonly CopyExampleTab[] Examples =
    [
        new(
            "stripe",
            "Stripe",
            "stripe",
            "Did a payment over $100 fail?",
            """{"id":"evt_demo_st_1","type":"invoice.payment_failed","livemode":true,"data":{"object":{"id":"in_9921","status":"open","amount_due":25000,"currency":"usd","customer_email":"ops@acme.example"}}}""",
            [
                new("invoice.payment_failed · $250.00 (open)", 0.93f, "forwarded", "Exceeds $100 threshold and failed."),
                new("invoice.payment_failed · $149.00 (past_due)", 0.91f, "forwarded", "Enterprise renewal failed."),
                new("invoice.payment_failed · $75.00 (open)", 0.58f, "review", "Near threshold; held in Review band."),
                new("invoice.payment_failed · $12.00 (retry)", 0.14f, "quarantined", "Small retry below $100 threshold."),
                new("charge.succeeded · $19.00 (paid)", 0.08f, "quarantined", "Normal successful charge.")
            ]),
        new(
            "sentry",
            "Sentry",
            "sentry",
            "Is this a production crash affecting customers?",
            """{"action":"created","data":{"issue":{"shortId":"PROD-482","title":"NpgsqlException: connection pool exhausted during checkout","culprit":"PaymentsController.ChargeAsync","level":"fatal","status":"unresolved"}}}""",
            [
                new("PROD-482 · NpgsqlException pool exhausted", 0.92f, "forwarded", "Fatal backend outage on checkout."),
                new("API-519 · TimeoutException charging card", 0.89f, "forwarded", "Production payment path impacted."),
                new("API-604 · HTTP 500 on /orders/export", 0.61f, "review", "Error-level without broad crash scope."),
                new("WEB-882 · Hydration mismatch warning", 0.12f, "quarantined", "Non-blocking client warning."),
                new("WEB-914 · ResizeObserver loop exceeded", 0.09f, "quarantined", "Benign browser diagnostic noise.")
            ]),
        new(
            "github",
            "GitHub",
            "github",
            "Does this issue report a leaked credential or security bug?",
            """{"action":"opened","repository":{"full_name":"acme/payments-api"},"sender":{"login":"sec-scanner[bot]"},"issue":{"title":"Leaked API key sk-live-9x8a7b6c5d4e3f2a in checkout config"}}""",
            [
                new("issue.opened · Leaked API key in checkout", 0.94f, "forwarded", "Credential exposure signal detected."),
                new("pr.opened · Bump openssl for CVE advisory", 0.88f, "forwarded", "Security dependency advisory."),
                new("issue.opened · Unexpected 403 on webhook endpoint", 0.56f, "review", "Possible auth defect; review needed."),
                new("issue.opened · Update README local setup note", 0.08f, "quarantined", "Documentation task only."),
                new("issue.opened · Feature request: dark mode toggle", 0.07f, "quarantined", "Routine enhancement request.")
            ]),
        new(
            "support",
            "Support",
            "generic",
            "Is an enterprise customer reporting a production outage right now?",
            """{"type":"ticket.updated","plan":"enterprise","severity":"critical","subject":"Production checkout down for all EU customers"}""",
            [
                new("ticket · Enterprise: production checkout down", 0.92f, "forwarded", "Enterprise outage reported."),
                new("ticket · API returning 503 on billing sync", 0.87f, "forwarded", "Active service disruption."),
                new("ticket · Slow report export since deploy", 0.62f, "review", "Performance issue; unclear impact."),
                new("ticket · Question about annual invoice PDF", 0.10f, "quarantined", "Routine billing inquiry."),
                new("ticket · Feature request for CSV columns", 0.06f, "quarantined", "Non-urgent product feedback.")
            ])
    ];

    // 6-card Architecture & Trust grid
    public const string ArchitectureTitle = "Engineered so nothing disappears silently";
    public const string ArchitectureSubtitle = "Conservative defaults for production webhooks, whether you use Cloud or run Docker locally.";

    public static readonly CopyArchitectureCard[] ArchitectureCards =
    [
        new("48h Quarantine Log", "Every dropped payload stays inspectable in daily-partitioned Postgres 17 tables for 48 hours and cleans up with DROP TABLE.", "PARTITION BY RANGE"),
        new("Review Band", "Scores between your review floor (0.45) and threshold (0.80) never get silently discarded. Inspect and label them with one click.", "0.45 – 0.80"),
        new("Fail-Safe Unscored Mode", "When an AI provider trips its circuit breaker (5 errors in 30s), up to 5 events/min forward as Unscored and excess events stay Held.", "CIRCUIT BREAKER"),
        new("Burst Flood Digest", "Default cap of 10 alerts/minute per endpoint. Spikes roll into a single 60-second digest instead of flooding Slack or PagerDuty.", "10/MIN -> DIGEST"),
        new("6 Verified HMAC Presets", "Raw-byte fixed-time verification before JSON parsing for Stripe, GitHub (with ping), Sentry, Paddle, Standard Webhooks/Svix, and Notify.", "ARRAYPOOL 256 KB"),
        new("Zero Vendor Lock-In AI", "Pure HttpClient + System.Text.Json adapters for Clef-Flash, Jev, OpenRouter/OpenAI-compatible BYOK, local Ollama, and deterministic rules.", "NO VENDOR SDKS")
    ];

    // Privacy & retention
    public const string DataPromiseTitle = "What we send and what we keep";
    public static readonly (string Label, string Detail)[] DataPromiseItems =
    [
        ("Verified before parsing", "HMAC signatures are checked on raw bytes before JsonDocument.Parse (MaxDepth = 16)."),
        ("Scrubbed before AI", "Four-stage NonBacktracking scrubber strips tokens, URL query secrets, Luhn card numbers, and emails."),
        ("Encrypted at rest", "HMAC secrets, BYOK API keys, and destination configs use AES-256-GCM with row-bound AAD."),
        ("No silent deletes", "Dropped payloads stay visible for 48 hours. Rotate any token or delete the entire endpoint in one click.")
    ];

    // Pricing / Cloud vs Self-Hosted
    public const string PricingTitle = "Simple pricing. Same codebase.";
    public const string PricingSubtitle = "Start free with 500 events/mo, use Pro free during Early Access, or self-host free with Docker.";
    public const string SelfHostedDockerCommand = "docker compose -f docker-compose.selfhosted.yml up -d";

    public static readonly CopyPricingTier[] PricingTiers =
    [
        new(
            "Free",
            "$0",
            "500 events / mo",
            "24h anonymous endpoints or permanent with Magic Link sign-in.",
            [
                "24h anonymous or permanent with Magic Link",
                "All 6 HMAC presets + 9 Notify channels",
                "48h quarantine log + JSON Feed 1.1",
                "BYOK OpenRouter / OpenAI-compatible AI"
            ],
            false),
        new(
            "Pro",
            "$9 / mo",
            "15,000 events / mo · Free during Early Access",
            "Billing isn't open yet. Sign in free during Early Access—we'll email before charging anything.",
            [
                "Raised 15,000 events / mo quota",
                "Managed Cloudflare clef-flash ZDR scoring",
                "Permanent multi-endpoint workspace (/my/endpoints)",
                "Rule history + 48h scrubbed quarantine log"
            ],
            true),
        new(
            "Self-Hosted",
            "Free / Docker",
            "Unlimited local events",
            "Single container + Postgres 17. Runs comfortably in 512 MB RAM.",
            [
                "Single container + Postgres 17 (FSL-1.1-Apache-2.0)",
                "Local admin login (/login) + delivery log",
                "Optional local Ollama (zero cloud calls)",
                "Auto-migrates schema on boot"
            ],
            false)
    ];

    // FAQ
    public const string FaqTitle = "Frequently asked questions";
    public static readonly CopyFaqItem[] Faq =
    [
        new(
            "Do you verify webhook signatures?",
            "Yes. We support HMAC-SHA256 verification on raw request bytes (using fixed-time comparison) for Stripe, GitHub (including signed ping), Sentry, Paddle, Standard Webhooks/Svix, and RecurPixel.Notify."),
        new(
            "What happens if the scoring provider goes down?",
            "Each provider has a circuit breaker that opens after 5 consecutive failures in 30 seconds. While open, up to 5 events per minute forward marked as Unscored, the rest are Held, and a single recovery summary fires when scoring returns."),
        new(
            "What if a destination keeps returning 404 or 401?",
            "Terminal responses (401, 403, 404, 410, invalid payload, SSRF blocks) go straight to DLQ without pointless retries. After 5 consecutive terminal failures, the destination auto-pauses with a persistent banner so you can fix and re-enable it."),
        new(
            "Can I use this without Slack or Discord?",
            "Yes. Every endpoint includes a private JSON Feed 1.1 URL with weak ETags and 304 Not Modified support. You can also send signed webhooks, Telegram, Teams, Google Chat, PagerDuty, ntfy, or Pushover."),
        new(
            "Do I lose my anonymous endpoint if I close the tab?",
            "Your manage URL is shown once after creation. Save or download the .txt copy. Only its SHA-256 hash is stored, so we cannot recover a lost manage link.")
    ];

    // Endpoint / Wizard / Errors
    public const string InvalidLinkTitle = "Invalid or missing manage link";
    public const string InvalidLinkBody =
        "This endpoint requires the one-time manage link issued when it was created. " +
        "If you opened the link with its #token fragment, wait a moment while we exchange it for an HttpOnly session cookie.";

    public const string ManageLinkOnceBannerTitle = "Save your manage link now";
    public const string ManageLinkOnceBannerBody =
        "This URL is the only credential for editing rules, viewing dropped events, or rotating tokens. We store only its SHA-256 hash.";

    public const string FooterNote = "8080.sh — Calm, dense engineering instrument for webhook triage.";
}
