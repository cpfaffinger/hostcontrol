using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages;

/// <summary>Admin only (convention in Program.cs).</summary>
public sealed class UsersModel(HubDbContext db, UserManager<HubUser> users, InviteService invites, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public sealed record Row(string Id, string Name, string Role, int Passkeys, DateTimeOffset CreatedAt, DateTimeOffset? OpenCodeUntil, bool IsMe);
    public sealed record CodeView(string User, string Code, string Until, string Url);

    public List<Row> Rows { get; private set; } = [];
    public CodeView? NewCode { get; private set; }

    public async Task OnGetAsync()
    {
        if (TempData["NewCode"] is string packed && packed.Split('|') is [var u, var c, var until])
            NewCode = new CodeView(u, c, until, options.Value.PublicBase + "/Login");

        var me = users.GetUserId(User);
        var now = DateTimeOffset.UtcNow;
        var list = await db.Users.OrderBy(u => u.UserName).ToListAsync();
        var passkeys = await db.Set<IdentityUserPasskey<string>>().GroupBy(p => p.UserId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var codes = await db.InviteCodes.Where(i => i.UsedAt == null && i.ExpiresAt > now)
            .GroupBy(i => i.UserId).Select(g => new { g.Key, Until = g.Max(i => i.ExpiresAt) }).ToListAsync();
        var roleOf = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id select new { ur.UserId, r.Name }).ToListAsync();
        Rows = list.Select(u => new Row(u.Id, u.UserName!,
            Pick(roleOf.Where(r => r.UserId == u.Id).Select(r => r.Name!)),
            passkeys.FirstOrDefault(p => p.Key == u.Id)?.Count ?? 0, u.CreatedAt,
            codes.FirstOrDefault(c => c.Key == u.Id)?.Until, u.Id == me)).ToList();
    }

    private static string Pick(IEnumerable<string> roles)
    {
        var set = roles.ToHashSet();
        return set.Contains(Roles.Admin) ? Roles.Admin : set.Contains(Roles.Operator) ? Roles.Operator : Roles.Viewer;
    }

    public async Task<IActionResult> OnPostInviteAsync(string name, string? role)
    {
        try
        {
            var created = await invites.CreateAsync(name, User.Identity?.Name, Roles.IsValid(role) ? role! : Roles.Viewer);
            await audit.WriteAsync("user-invite", true, detail: $"{created.User.UserName} ({role ?? "bestehend"})");
            TempData["NewCode"] = $"{created.User.UserName}|{Secrets.FormatCode(created.Code)}|{Display.Time(created.ExpiresAt)}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRoleAsync(string id, string role)
    {
        if (!Roles.IsValid(role)) return BadRequest();
        var user = await users.FindByIdAsync(id);
        if (user is null) return RedirectToPage();
        if (user.Id == users.GetUserId(User))
        {
            TempData["FlashError"] = "Die eigene Rolle ändert ein anderer Admin.";
            return RedirectToPage();
        }
        if (role != Roles.Admin && await users.IsInRoleAsync(user, Roles.Admin) && (await users.GetUsersInRoleAsync(Roles.Admin)).Count <= 1)
        {
            TempData["FlashError"] = "Es muss mindestens einen Admin geben.";
            return RedirectToPage();
        }
        await Roles.SetAsync(users, user, role);
        await audit.WriteAsync("user-role", true, detail: $"{user.UserName} → {role}");
        TempData["Flash"] = $"{user.UserName} ist jetzt {Roles.Label(role)} (gilt ab der nächsten Anmeldung).";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string id)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return RedirectToPage();
        if (user.Id == users.GetUserId(User))
        {
            TempData["FlashError"] = "Das eigene Konto kann hier nicht gelöscht werden.";
            return RedirectToPage();
        }
        await users.DeleteAsync(user);
        await audit.WriteAsync("user-delete", true, detail: user.UserName);
        TempData["Flash"] = $"Benutzer {user.UserName} gelöscht.";
        return RedirectToPage();
    }
}
