using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages;

public sealed class IndexModel(HubDbContext db, AgentClient agents) : PageModel
{
    /// <summary>
    /// How long the overview waits for the agents. All are asked at once, so one dead agent (behind Cloudflare it
    /// may take 15 s and more to fail) delays the page by this much at most and the others still show.
    /// </summary>
    private static readonly TimeSpan AgentWait = TimeSpan.FromSeconds(8);

    public sealed record Row(Server Server, List<UnitSummary>? Units, string? Error);

    public List<Row> Rows { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var servers = await db.Servers.AsNoTracking().OrderBy(s => s.Name).ToListAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(AgentWait);
        var tasks = servers.Select(async s =>
        {
            if (!s.IsEnrolled) return new Row(s, null, null);
            var r = await agents.GetAsync(s, "v1/units", ProtocolJson.Default.ListUnitSummary, cts.Token);
            return new Row(s, r.Value, r.Ok ? null : r.Error);
        }).ToList();
        Rows = (await Task.WhenAll(tasks)).ToList();

        // A user who left the page cut the requests short: that says nothing about the agents.
        if (HttpContext.RequestAborted.IsCancellationRequested) return;

        // Update only the two fields, row by row: a server deleted meanwhile must not fail the page.
        var now = DateTimeOffset.UtcNow;
        foreach (var row in Rows.Where(r => r.Server.IsEnrolled))
        {
            row.Server.LastError = row.Error;
            if (row.Error is null) row.Server.LastSeenAt = now;
            var id = row.Server.Id;
            if (row.Error is null)
                await db.Servers.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, (string?)null).SetProperty(s => s.LastSeenAt, now));
            else
                await db.Servers.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, row.Error));
        }
    }
}
