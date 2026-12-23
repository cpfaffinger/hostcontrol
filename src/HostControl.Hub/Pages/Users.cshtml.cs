using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages;

/// <summary>Admin only (convention in Program.cs).</summary>
public sealed class UsersModel(UserManager<HubUser> users, UserAdminService admin, InviteService invites, AuditService audit, IOptions<HubOptions> options) : PageModel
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
        Rows = (await admin.ListAsync()).Select(u => new Row(u.Id, u.Name, u.Role, u.Passkeys, u.CreatedAt, u.OpenCodeUntil, u.Id == me)).ToList();
    }

    public async Task<IActionResult> OnPostInviteAsync(string name, string? role)
    {
        try
        {
            var created = await invites.CreateAsync(name, User.Identity?.Name, Roles.IsValid(role) ? role! : Roles.Viewer);
            await audit.WriteAsync("user-invite", true, detail: created.Describe());
            // The form for a new user was filled in with a name that exists: the code is for that user, as they are.
            if (created.Existing && role is not null && role != created.Role)
                TempData["Flash"] = $"{created.User.UserName} gibt es schon und bleibt {Roles.Label(created.Role)}. Die Rolle lässt sich in der Liste ändern.";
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
        switch (await admin.SetRoleAsync(users.GetUserId(User)!, user, role))
        {
            case UserAdminService.Refusal.Self:
                TempData["FlashError"] = "Die eigene Rolle ändert ein anderer Admin.";
                return RedirectToPage();
            case UserAdminService.Refusal.LastAdmin:
                TempData["FlashError"] = "Es muss mindestens einen Admin geben.";
                return RedirectToPage();
            case UserAdminService.Refusal.Changed:
                await audit.WriteAsync("user-role", false, detail: $"{user.UserName} → {role}: {Api.HubApi.ChangedMeanwhile}");
                TempData["FlashError"] = $"Rolle von {user.UserName} nicht geändert: Der Benutzer wurde gleichzeitig von jemand anderem geändert. Bitte prüfen und erneut versuchen.";
                return RedirectToPage();
        }
        await audit.WriteAsync("user-role", true, detail: $"{user.UserName} → {role}");
        TempData["Flash"] = $"{user.UserName} ist jetzt {Roles.Label(role)} (gilt ab der nächsten Anmeldung).";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string id)
    {
        var user = await users.FindByIdAsync(id);
        if (user is null) return RedirectToPage();
        switch (await admin.DeleteAsync(users.GetUserId(User)!, user))
        {
            case UserAdminService.Refusal.Self:
                TempData["FlashError"] = "Das eigene Konto kann hier nicht gelöscht werden.";
                return RedirectToPage();
            case UserAdminService.Refusal.LastAdmin:
                TempData["FlashError"] = "Der letzte Admin kann nicht gelöscht werden.";
                return RedirectToPage();
            case UserAdminService.Refusal.Changed:
                await audit.WriteAsync("user-delete", false, detail: $"{user.UserName}: {Api.HubApi.ChangedMeanwhile}");
                TempData["FlashError"] = $"{user.UserName} nicht gelöscht: Der Benutzer wurde gleichzeitig von jemand anderem geändert. Bitte prüfen und erneut versuchen.";
                return RedirectToPage();
        }
        await audit.WriteAsync("user-delete", true, detail: user.UserName);
        TempData["Flash"] = $"Benutzer {user.UserName} gelöscht.";
        return RedirectToPage();
    }
}
