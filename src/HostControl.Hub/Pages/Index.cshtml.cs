using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages;

/// <summary>
/// The overview answers at once from the hub's unit lists (<see cref="UnitCache"/>) and does not wait for any agent.
/// Lists older than <see cref="MaxAge"/> are reloaded by the browser, every server on its own (handler "Server"),
/// so a slow or dead agent delays only its own card.
/// </summary>
public sealed class IndexModel(HubDbContext db, UnitCache cache) : PageModel
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(20);

    public sealed record Row(Server Server, UnitSnapshot? Snapshot)
    {
        /// <summary>The current list, or after a failed fetch the last known one (marked on the card).</summary>
        public IReadOnlyList<UnitSummary>? Units => Snapshot?.Units ?? Snapshot?.LastKnownUnits;
        public bool ShowsLastKnown => Snapshot is { Units: null, LastKnownUnits: not null };
        public string? Error => Server.IsEnrolled ? Snapshot?.Error : null;
        /// <summary>No list yet: the card shows a placeholder until the browser has loaded it.</summary>
        public bool Loading => Server.IsEnrolled && Snapshot is null;
        public bool Stale => Server.IsEnrolled && (Snapshot is null || Snapshot.Age > MaxAge);
        public bool Connected => Server.IsEnrolled && Snapshot is { Error: null };
    }

    public List<Row> Rows { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var servers = await db.Servers.AsNoTracking().OrderBy(s => s.Name).ToListAsync();
        Rows = servers.Select(s => new Row(s, cache.Get(s.Id))).ToList();
    }

    /// <summary>One server's card, with a list at most <see cref="MaxAge"/> old (fetched now if needed).</summary>
    public async Task<IActionResult> OnGetServerAsync(Guid id)
    {
        var server = await db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        if (server is null) return NotFound();
        var snapshot = server.IsEnrolled ? await cache.GetAsync(id, MaxAge, HttpContext.RequestAborted) : null;
        return Partial("_ServerCard", new Row(server, snapshot));
    }
}
