using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages;

/// <summary>Personal access tokens for the API. Only here (signed in with a passkey) can tokens be created; the API itself cannot.</summary>
public sealed class TokensModel(UserManager<HubUser> users, HubDbContext db, ApiTokenService tokens, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public sealed record Row(ApiToken Token, string Owner, IReadOnlyList<string> Scopes, IReadOnlyList<string> Usable, IReadOnlyList<string> Servers, string Status, bool Active);

    public static readonly int[] Lifetimes = [30, 90, 365, 0];

    public List<Row> Mine { get; private set; } = [];
    public List<Row> Others { get; private set; } = [];
    public List<Server> AllServers { get; private set; } = [];
    public string Role { get; private set; } = Roles.Viewer;
    public string? NewToken { get; private set; }
    public string? NewTokenName { get; private set; }
    public string Base => options.Value.PublicBase;

    public async Task OnGetAsync()
    {
        if (TempData["NewToken"] is string packed && packed.Split('|', 2) is [var secret, var name])
        {
            NewToken = secret;
            NewTokenName = name;
        }
        var me = users.GetUserId(User)!;
        Role = await ApiTokenService.RoleOfAsync(db, me);
        AllServers = await db.Servers.AsNoTracking().OrderBy(s => s.Name).ToListAsync();
        var names = AllServers.ToDictionary(s => s.Id, s => s.Name);
        var roles = new Dictionary<string, string>();
        var now = DateTimeOffset.UtcNow;

        foreach (var t in await tokens.ListAsync(Roles.IsAdmin(User) ? null : me))
        {
            if (!roles.TryGetValue(t.UserId, out var ownerRole)) roles[t.UserId] = ownerRole = await ApiTokenService.RoleOfAsync(db, t.UserId);
            var scopes = ApiScopes.Parse(t.Scopes);
            var status = t.RevokedAt is not null ? "widerrufen" : t.ExpiresAt <= now ? "abgelaufen" : "aktiv";
            var row = new Row(t, t.User?.UserName ?? "?", scopes, ApiScopes.Effective(scopes, ownerRole),
                t.ServerIds.Select(id => names.GetValueOrDefault(id, "(entfernt)")).ToList(), status, t.IsActive(now));
            (t.UserId == me ? Mine : Others).Add(row);
        }
    }

    public async Task<IActionResult> OnPostCreateAsync(string? name, string? access, string[]? scopes, Guid[]? servers, int days)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        if (!Lifetimes.Contains(days))
        {
            TempData["FlashError"] = "Ungültige Laufzeit.";
            return RedirectToPage();
        }
        var role = await ApiTokenService.RoleOfAsync(db, user.Id);
        var limited = servers is { Length: > 0 };
        IEnumerable<string> chosen = access switch
        {
            "read" => ApiScopes.ReadPreset(role),
            "write" => ApiScopes.WritePreset(role),
            _ => scopes ?? [],
        };
        // Users are not tied to a server: the presets leave those scopes out for a token limited to servers.
        if (limited && access is "read" or "write") chosen = chosen.Where(s => s is not (ApiScopes.UsersRead or ApiScopes.UsersWrite));
        try
        {
            var created = await tokens.CreateAsync(user, role, name, chosen, servers ?? [], days > 0 ? TimeSpan.FromDays(days) : null);
            await audit.WriteAsync("api-token-create", true,
                detail: $"{created.Token.Name} ({created.Token.Prefix}…): {created.Token.Scopes}" + (limited ? $"; servers {servers!.Length}" : ""));
            TempData["NewToken"] = $"{created.Secret}|{created.Token.Name}";
            // To the token, which is shown only now (not to the form further down).
            return RedirectToPage(null, null, "created");
        }
        catch (ArgumentException ex)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid id)
    {
        var me = users.GetUserId(User)!;
        var token = await tokens.RevokeAsync(id, Roles.IsAdmin(User) ? null : me);
        if (token is null) return RedirectToPage();
        await audit.WriteAsync("api-token-revoke", true, detail: $"{token.Name} ({token.Prefix}…) von {token.User?.UserName}");
        TempData["Flash"] = $"Token „{token.Name}“ widerrufen. Er funktioniert ab sofort nicht mehr.";
        return RedirectToPage();
    }
}
