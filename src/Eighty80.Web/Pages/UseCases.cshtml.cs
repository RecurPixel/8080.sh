using Eighty80.Domain.Enums;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class UseCasesModel : PageModel
{
    public sealed record UseCaseCategory(
        string Id,
        string Title,
        string Examples,
        string Summary,
        string RuleText,
        EventRoute ExpectedRoute,
        string PayloadJson);

    public static readonly UseCaseCategory[] Categories =
    [
        new(
            "payments",
            "Payments & Billing",
            "Stripe · Paddle · Razorpay · Lemon Squeezy · Chargebee",
            "Skip routine successful charges and low-value retries. Alert only when real revenue or a subscription is at risk.",
            "Did a live payment over $100 fail?",
            EventRoute.Forwarded,
            """
            {
              "type": "invoice.payment_failed",
              "livemode": true,
              "data": { "object": { "status": "open", "amount_due": 25000, "currency": "usd" } }
            }
            """),
        new(
            "infra",
            "Errors, Logs & Infrastructure",
            "Sentry · Datadog · Grafana · CloudWatch · Kubernetes",
            "Filter out ResizeObserver warnings, transient probes, and debug noise. Page only for production crashes affecting real traffic.",
            "Is this a production crash affecting customers?",
            EventRoute.Forwarded,
            """
            {
              "source": "grafana",
              "severity": "critical",
              "alertname": "CheckoutPoolExhausted",
              "env": "production",
              "summary": "NpgsqlException across 3 pods"
            }
            """),
        new(
            "cicd",
            "Code & CI/CD",
            "GitHub · GitLab · Linear · Buildkite · Docker Hub",
            "Ignore typo PRs and routine dependency bumps. Escalate leaked credentials, security advisories, and broken production deploys.",
            "Does this report a leaked credential or security bug?",
            EventRoute.Forwarded,
            """
            {
              "event": "issue.opened",
              "repository": "acme/payments-api",
              "title": "Possible leaked credential in checkout config",
              "labels": ["security"]
            }
            """),
        new(
            "support",
            "Support, Forms & Internal Microservices",
            "Intercom · Zendesk · Typeform · custom HTTP POST events",
            "Route urgent enterprise outages or high-priority internal domain events while keeping routine questions searchable for 48 hours.",
            "Is an enterprise customer reporting an outage right now?",
            EventRoute.Review,
            """
            {
              "type": "ticket.created",
              "plan": "enterprise",
              "subject": "Export queue delayed in EU region",
              "priority": "high"
            }
            """),
        new(
            "automation",
            "No-Chat Polling & Automation",
            "JSON Feed 1.1 · cron jobs · curl · RSS/feed readers",
            "Skip Slack and Discord entirely. Poll matched, review, or quarantined events cheaply with weak ETags and 304 Not Modified.",
            "GET /feed/{feedToken}.json?route=forwarded|review|quarantined|all&since=<iso8601>",
            EventRoute.Quarantined,
            """
            {
              "version": "https://jsonfeed.org/version/1.1",
              "items": [
                {
                  "id": "019...",
                  "title": "charge.succeeded (0.02 · quarantined)",
                  "_x8080": { "score": 0.02, "route": "quarantined", "ai_provider": "clef-flash" }
                }
              ]
            }
            """)
    ];

    public void OnGet()
    {
    }
}
