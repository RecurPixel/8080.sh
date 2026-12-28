using Eighty80.Infrastructure.DecisionAi;
using Eighty80.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Eighty80.Web.Pages;

public sealed class StatusModel(AppDbContext db, DecisionCircuitBreaker breaker) : PageModel
{
    public bool DatabaseHealthy { get; private set; }
    public List<(string Provider, string State)> Breakers { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        try
        {
            DatabaseHealthy = await db.Database.CanConnectAsync(ct);
        }
        catch
        {
            DatabaseHealthy = false;
        }

        string[] providers = ["clef_flash", "jev", "openai_compat", "ollama", "rules"];
        Breakers = providers.Select(p => (p, breaker.GetState(p).ToString())).ToList();
    }
}
