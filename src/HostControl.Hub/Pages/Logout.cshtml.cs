using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages;

public sealed class LogoutModel(SignInManager<HubUser> signIn, UserAdminService admin, AuditService audit) : PageModel
{
    public IActionResult OnGet() => Redirect("/");

    /// <summary>
    /// Ends all sessions of the user, not only this browser's cookie: a session is nothing but its cookie, so a copy of
    /// it - or a page request still on its way, whose answer renews it - would keep it alive.
    /// </summary>
    public async Task<IActionResult> OnPostAsync()
    {
        var user = await signIn.UserManager.GetUserAsync(User);
        var ended = user is null || await admin.EndSessionsAsync(user);
        await signIn.SignOutAsync();
        await audit.WriteAsync("logout", ended, detail: ended ? null : "Cookie gelöscht, andere Sitzungen des Kontos nicht beendet");
        return Redirect("/Login");
    }
}
