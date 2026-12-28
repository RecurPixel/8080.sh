namespace Eighty80.Web.Copy;

public sealed record CopyExampleTab(string Id, string Label, string Source, string Rule, string Payload, string Outcome, string Why);
public sealed record CopyFaqItem(string Question, string Answer);
public sealed record CopyPresetSample(string Key, string Label, string DefaultRule, string PayloadJson);

/// <summary>
/// Centralized UI copy deck (v1). Loaded by Razor Pages so wording changes do not touch templates.
/// </summary>
public static class CopyDeck
{
    public const string BrandName = "8080.sh";
    public const string Tagline = "Plain-English webhook filter & router";

    // Hero
    public const string HeroHeadline = "Stop reading noisy webhooks. Write one sentence instead.";
    public const string HeroSubhead =
        "Point Stripe, Sentry, GitHub, Paddle, or any HTTP POST source at 8080.sh. " +
        "We score every payload against your plain-English rule (0.00–1.00), route matches to 9 notification channels or a JSON Feed, " +
        "and keep dropped events for 48 hours so nothing disappears silently.";
    public const string HeroPrimaryCta = "Try a sample below";
    public const string HeroSecondaryCta = "Read the docs";

    // Playground
    public const string PlaygroundTitle = "Test a rule on real webhook shapes";
    public const string PlaygroundSubtitle = "Three steps. No account required. We scrub secrets and PII before scoring.";
    public const string PlaygroundStep1 = "1. Pick a webhook payload";
    public const string PlaygroundStep2 = "2. Write a yes/no rule (max 200 chars)";
    public const string PlaygroundStep3 = "3. Score and create an endpoint";
    public const string PlaygroundRunButton = "Score payload";
    public const string PlaygroundCreateButton = "Create 24h endpoint with this rule";

    public static readonly CopyPresetSample[] PlaygroundPresets =
    [
        new(
            "stripe",
            "Stripe",
            "type == invoice.payment_failed && data.object.amount_due >= 5000",
            """
            {
              "id": "evt_1Q9xK2LkdIwHu7ix",
              "type": "invoice.payment_failed",
              "livemode": true,
              "data": {
                "object": {
                  "id": "in_1Q9xK2LkdIwHu7ix",
                  "status": "open",
                  "amount_due": 14900,
                  "currency": "usd",
                  "customer_email": "billing@acme.example"
                }
              }
            }
            """),
        new(
            "sentry",
            "Sentry",
            "data.issue.level == fatal || data.issue.level == error",
            """
            {
              "action": "created",
              "data": {
                "issue": {
                  "shortId": "API-482",
                  "title": "NpgsqlException: connection pool exhausted",
                  "culprit": "PaymentsController.ChargeAsync",
                  "level": "fatal",
                  "status": "unresolved"
                }
              }
            }
            """),
        new(
            "github",
            "GitHub",
            "action == opened && pull_request.title contains security",
            """
            {
              "action": "opened",
              "repository": { "full_name": "acme/payments-api" },
              "sender": { "login": "dependabot[bot]" },
              "ref": "refs/heads/main",
              "pull_request": { "title": "Bump openssl for security advisory" }
            }
            """),
        new(
            "paddle",
            "Paddle",
            "event_type == subscription.canceled || event_type == transaction.payment_failed",
            """
            {
              "event_id": "evt_01j8x2paddle99",
              "event_type": "transaction.payment_failed",
              "occurred_at": "2026-12-28T06:00:00Z",
              "data": { "id": "txn_01j8x2", "status": "past_due" }
            }
            """),
        new(
            "stdwebhooks",
            "Standard Webhooks / Svix",
            "data.status == failed",
            """
            {
              "type": "payout.updated",
              "timestamp": "2026-12-28T06:00:00Z",
              "data": { "id": "po_9812", "status": "failed" }
            }
            """),
        new(
            "notify",
            "RecurPixel.Notify",
            "severity == critical || route contains pager",
            """
            {
              "type": "alert.triggered",
              "severity": "critical",
              "route": "ops-pager",
              "service": "checkout-worker"
            }
            """)
    ];

    // How it works
    public const string HowItWorksTitle = "How it works";
    public static readonly (string Step, string Title, string Body)[] HowItWorksSteps =
    [
        ("01", "Verify raw bytes first", "We read up to 256 KB into a pooled buffer and verify your preset HMAC signature before parsing JSON."),
        ("02", "Extract allowlist & scrub PII", "Only configured dot-path fields remain. Secret keys, Bearer/API tokens, URL query secrets, Luhn card numbers, and emails are redacted before scoring."),
        ("03", "Score, route, and retain", "Scores at or above your threshold forward immediately. Middle scores sit in review. Dropped payloads stay queryable for 48 hours.")
    ];

    // Examples tabs
    public const string ExamplesTitle = "Four noisy streams, cleaned up";
    public static readonly CopyExampleTab[] Examples =
    [
        new(
            "stripe",
            "Stripe",
            "invoice.payment_failed",
            "Alert when a failed invoice is $50 or more.",
            """{"type":"invoice.payment_failed","data":{"object":{"amount_due":14900,"status":"open"}}}""",
            "Forwarded · 0.94",
            "Small $5 retries stay in quarantined instead of waking someone up."),
        new(
            "sentry",
            "Sentry",
            "issue.created",
            "Alert on fatal checkout errors; skip known warnings.",
            """{"action":"created","data":{"issue":{"level":"fatal","title":"connection pool exhausted"}}}""",
            "Forwarded · 0.91",
            "Level warnings and transient client disconnects drop quietly to the 48h log."),
        new(
            "github",
            "GitHub",
            "pull_request.opened",
            "Notify only when a PR touches security or auth.",
            """{"action":"opened","pull_request":{"title":"Bump openssl for security advisory"}}""",
            "Forwarded · 0.88",
            "Routine doc typos and branch sync pings never hit team chat."),
        new(
            "support",
            "Support",
            "ticket.updated",
            "Escalate enterprise outages mentioning production down.",
            """{"type":"ticket.updated","plan":"enterprise","subject":"Production checkout down"}""",
            "Review · 0.62",
            "Borderline wording lands in review instead of creating alert fatigue.")
    ];

    // Nothing disappears silently
    public const string SilentLossTitle = "Nothing disappears silently";
    public const string SilentLossBody =
        "Filters fail in one scary way: they drop something you needed. 8080.sh keeps every quarantined, review, and unscored event " +
        "metadata row for 30 days and scrubbed payloads in daily-partitioned Postgres tables for 48 hours (dropped cleanly with DROP TABLE, zero bloat). " +
        "When your AI provider trips its circuit breaker, up to 5 events/minute still forward as Unscored and excess events are Held until scoring recovers.";

    // Privacy & retention
    public const string DataPromiseTitle = "What we send and what we keep";
    public static readonly (string Label, string Detail)[] DataPromiseItems =
    [
        ("Verified before parsing", "HMAC signatures are checked on raw bytes before JsonDocument.Parse (MaxDepth = 16)."),
        ("Scrubbed before AI", "Four-stage NonBacktracking scrubber strips tokens, URL query secrets, Luhn card numbers, and emails."),
        ("Encrypted at rest", "HMAC secrets, BYOK API keys, and destination configs use AES-256-GCM with row-bound AAD."),
        ("No silent deletes", "Dropped payloads stay visible for 48 hours. Rotate any token or delete the entire endpoint in one click.")
    ];

    // Pricing
    public const string PricingTitle = "Simple pricing";
    public const string PricingSubtitle = "One codebase ships both Cloud SaaS and Self-Hosted Docker.";
    public static readonly (string Name, string Price, string Quota, string Note)[] PricingTiers =
    [
        ("Sandbox", "$0", "24h anonymous endpoint", "Try the live pipeline with no signup."),
        ("Free", "$0 / mo", "500 events / mo", "48h payload retention, 9 channels + JSON Feed."),
        ("Pro", "$19 / mo", "25,000 events / mo", "Multiple endpoints, BYOK AI, priority retries."),
        ("Self-Hosted", "MIT / Docker", "Unlimited local events", "Run with Postgres 17 + optional local Ollama.")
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
