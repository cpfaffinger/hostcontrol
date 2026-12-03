using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages;

public sealed class UsersModel(HubDbContext db, UserManager<HubUser> users, InviteService invites, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public sealed record Row(string Id, string Name, int Passkeys, DateTimeOffset CreatedAt, DateTimeOffset? OpenCodeUntil);
    public sealed record CodeView(string User, string Code, string Until, string Url);

    public List<Row> Rows { get; private set; } = [];
    public CodeView? NewCode { get; private set; }

    public async Task OnGetAsync()
    {
        if (TempData["NewCode"] is string packed && packed.Split('|') is [var u, var c, var until])
            NewCode = new CodeView(u, c, until, options.Value.PublicBase + "/Enroll");

        var now = DateTimeOffset.UtcNow;
        var list = await db.Users.OrderBy(u => u.UserName).ToListAsync();
        var passkeys = await db.Set<IdentityUserPasskey<string>>().GroupBy(p => p.UserId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var codes = await db.InviteCodes.Where(i => i.UsedAt == null && i.ExpiresAt > now)
            .GroupBy(i => i.UserId).Select(g => new { g.Key, Until = g.Max(i => i.ExpiresAt) }).ToListAsync();
        Rows = list.Select(u => new Row(u.Id, u.UserName!, passkeys.FirstOrDefault(p => p.Key == u.Id)?.Count ?? 0, u.CreatedAt,
            codes.FirstOrDefault(c => c.Key == u.Id)?.Until)).ToList();
    }

    public async Task<IActionResult> OnPostInviteAsync(string name)
    {
        try
        {
            var created = await invites.CreateAsync(name, User.Identity?.Name);
            await audit.WriteAsync("user-invite", true, detail: created.User.UserName);
            TempData["NewCode"] = $"{created.User.UserName}|{Secrets.FormatCode(created.Code)}|{Display.Time(created.ExpiresAt)}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            TempData["FlashError"] = ex.Message;
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string id)
    {
        var user = await users.FindByIdAsync(id);
        var me = await users.GetUserAsync(User);
        if (user is null || me is null) return RedirectToPage();
        if (user.Id == me.Id)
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
