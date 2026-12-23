using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace HostControl.Hub.Pages;

[EnableRateLimiting("auth")]
public sealed class LoginModel(SignInManager<HubUser> signIn, AuditService audit, ILogger<LoginModel> log) : PageModel
{
    public string ReturnUrl { get; private set; } = "/";

    public IActionResult OnGet(string? returnUrl)
    {
        ReturnUrl = SafeReturn(returnUrl);
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect(ReturnUrl);
        return Page();
    }

    public async Task<IActionResult> OnPostOptionsAsync()
    {
        var json = await signIn.MakePasskeyRequestOptionsAsync(null);
        return Content(json, "application/json");
    }

    public async Task<IActionResult> OnPostVerifyAsync([FromBody] PasskeyPost? body, string? returnUrl)
    {
        PasskeyAssertionResult<HubUser> assertion;
        try
        {
            assertion = await signIn.PerformPasskeyAssertionAsync(body?.Credential!);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            log.LogWarning("passkey login without a valid request: {Reason}", ex.Message);
            await audit.WriteAnonymousFailureAsync("login", "Anfrage abgelaufen oder unvollständig");
            return PasskeyAnswers.Expired();
        }
        if (!assertion.Succeeded || assertion.User is null)
        {
            log.LogWarning("passkey login failed: {Reason}", assertion.Failure?.Message);
            await audit.WriteAnonymousFailureAsync("login", assertion.Failure?.Message ?? "passkey not accepted");
            return new JsonResult(new { error = "Passkey wurde nicht akzeptiert." }) { StatusCode = 401 };
        }
        // Store the new signature counter / last use, then sign in.
        await signIn.UserManager.AddOrUpdatePasskeyAsync(assertion.User, assertion.Passkey);
        await signIn.SignInAsync(assertion.User, isPersistent: false, authenticationMethod: "passkey");
        await audit.WriteAsync("login", true, user: assertion.User.UserName);
        return new JsonResult(new { redirect = SafeReturn(returnUrl) });
    }

    private string SafeReturn(string? url) => !string.IsNullOrEmpty(url) && Url.IsLocalUrl(url) ? url : "/";
}

internal static class PasskeyAnswers
{
    /// <summary>
    /// The browser answered a request the hub no longer knows: its cookie lives five minutes, and a second tab replaces
    /// it. Identity reports that as an exception, not as a failed attempt.
    /// </summary>
    public static JsonResult Expired() => new(new { error = "Zeit abgelaufen – bitte erneut versuchen." }) { StatusCode = 400 };
}
