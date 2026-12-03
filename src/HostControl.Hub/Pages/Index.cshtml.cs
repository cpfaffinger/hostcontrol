using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages;

public sealed class IndexModel(HubDbContext db, AgentClient agents) : PageModel
{
    public sealed record Row(Server Server, List<UnitSummary>? Units, string? Error);

    public List<Row> Rows { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var servers = await db.Servers.OrderBy(s => s.Name).ToListAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var tasks = servers.Select(async s =>
        {
            if (!s.IsEnrolled) return new Row(s, null, null);
            var r = await agents.GetAsync(s, "v1/units", ProtocolJson.Default.ListUnitSummary, cts.Token);
            return new Row(s, r.Value, r.Ok ? null : r.Error);
        }).ToList();
        Rows = (await Task.WhenAll(tasks)).ToList();

        var now = DateTimeOffset.UtcNow;
        foreach (var row in Rows.Where(r => r.Server.IsEnrolled))
        {
            row.Server.LastError = row.Error;
            if (row.Error is null) row.Server.LastSeenAt = now;
        }
        await db.SaveChangesAsync();
    }
}
