using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages;

public sealed class LogoutModel(SignInManager<HubUser> signIn, AuditService audit) : PageModel
{
    public IActionResult OnGet() => Redirect("/");

    public async Task<IActionResult> OnPostAsync()
    {
        await audit.WriteAsync("logout", true);
        await signIn.SignOutAsync();
        return Redirect("/Login");
    }
}
