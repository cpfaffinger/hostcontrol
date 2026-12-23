using HostControl.Hub.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages;

/// <summary>The audit log, newest first, with the filters of the API's listAudit in the query string (so that other pages can link to a part of it).</summary>
public sealed class AuditModel(HubDbContext db) : PageModel
{
    public const int PageSize = 500;

    /// <summary>A user name also finds what the user's API tokens did ("alice [deploy-bot]").</summary>
    [BindProperty(SupportsGet = true, Name = "user")] public string? UserFilter { get; set; }
    [BindProperty(SupportsGet = true, Name = "server")] public string? ServerFilter { get; set; }
    /// <summary>kind/name, or only the name.</summary>
    [BindProperty(SupportsGet = true, Name = "unit")] public string? UnitFilter { get; set; }
    /// <summary>Start of the action's name.</summary>
    [BindProperty(SupportsGet = true, Name = "action")] public string? ActionFilter { get; set; }
    /// <summary>Only entries with a smaller id (paging).</summary>
    [BindProperty(SupportsGet = true, Name = "before")] public long? Before { get; set; }

    public List<AuditEntry> Entries { get; private set; } = [];

    /// <summary>Smallest id of this page when there are older entries.</summary>
    public long? Older { get; private set; }

    public bool Filtered => new[] { UserFilter, ServerFilter, UnitFilter, ActionFilter }.Any(f => !string.IsNullOrWhiteSpace(f));

    public async Task OnGetAsync()
    {
        IQueryable<AuditEntry> q = db.Audit.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(UserFilter))
        {
            var user = UserFilter.Trim();
            var tokens = user + " [";
            q = q.Where(e => e.User == user || e.User!.StartsWith(tokens));
        }
        if (!string.IsNullOrWhiteSpace(ServerFilter))
        {
            var server = ServerFilter.Trim().ToLowerInvariant();
            q = q.Where(e => e.Server == server);
        }
        if (!string.IsNullOrWhiteSpace(UnitFilter))
        {
            var unit = UnitFilter.Trim();
            var name = "/" + unit;
            q = q.Where(e => e.Unit == unit || e.Unit!.EndsWith(name));
        }
        if (!string.IsNullOrWhiteSpace(ActionFilter))
        {
            var action = ActionFilter.Trim();
            q = q.Where(e => e.Action.StartsWith(action));
        }
        if (Before is { } before) q = q.Where(e => e.Id < before);
        Entries = await q.OrderByDescending(e => e.Id).Take(PageSize + 1).ToListAsync();
        if (Entries.Count <= PageSize) return;
        Entries.RemoveAt(PageSize);
        Older = Entries[^1].Id;
    }
}
