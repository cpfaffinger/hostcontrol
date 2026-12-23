using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;

namespace HostControl.Hub.Pages;

/// <summary>Step 1: redeem a one-time code. Step 2: register a passkey for that user, then sign in.</summary>
[EnableRateLimiting("auth")]
public sealed class EnrollModel(
    InviteService invites,
    SignInManager<HubUser> signIn,
    AuditService audit,
    IDataProtectionProvider dp,
    ILogger<EnrollModel> log) : PageModel
{
    private const string CookieName = "hc_enroll";
    private static readonly TimeSpan CookieLifetime = TimeSpan.FromMinutes(15);

    public InviteCode? Invite { get; private set; }
    public string? Error { get; private set; }

    private ITimeLimitedDataProtector Protector => dp.CreateProtector("HostControl.Enroll.v1").ToTimeLimitedDataProtector();

    public async Task OnGetAsync() => Invite = await FromCookieAsync();

    public async Task<IActionResult> OnPostAsync(string? code)
    {
        var invite = code is null ? null : await invites.FindValidAsync(code);
        if (invite is null)
        {
            await audit.WriteAnonymousFailureAsync("invite-redeem", "unknown or expired code");
            Error = "Code unbekannt, schon benutzt oder abgelaufen.";
            return Page();
        }
        Response.Cookies.Append(CookieName, Protector.Protect(invite.Id.ToString(), CookieLifetime), new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            MaxAge = CookieLifetime,
            Path = "/Enroll",
        });
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostOptionsAsync()
    {
        var invite = await FromCookieAsync();
        if (invite?.User is not { } user) return new JsonResult(new { error = "Code abgelaufen, bitte neu eingeben." }) { StatusCode = 400 };
        var json = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = user.Id,
            Name = user.UserName!,
            DisplayName = string.IsNullOrEmpty(user.DisplayName) ? user.UserName! : user.DisplayName,
        });
        return Content(json, "application/json");
    }

    public async Task<IActionResult> OnPostRegisterAsync([FromBody] PasskeyPost? body)
    {
        var invite = await FromCookieAsync();
        if (invite?.User is not { } user) return new JsonResult(new { error = "Code abgelaufen, bitte neu eingeben." }) { StatusCode = 400 };

        PasskeyAttestationResult attestation;
        try
        {
            attestation = await signIn.PerformPasskeyAttestationAsync(body?.Credential!);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            log.LogWarning("passkey registration of {User} without a valid request: {Reason}", user.UserName, ex.Message);
            await audit.WriteAsync("passkey-add", false, detail: "Anfrage abgelaufen oder unvollständig", user: user.UserName);
            return PasskeyAnswers.Expired();
        }
        if (!attestation.Succeeded)
        {
            log.LogWarning("passkey registration failed for {User}: {Reason}", user.UserName, attestation.Failure?.Message);
            await audit.WriteAsync("passkey-add", false, detail: attestation.Failure?.Message, user: user.UserName);
            return new JsonResult(new { error = "Passkey konnte nicht registriert werden." }) { StatusCode = 400 };
        }
        var passkey = attestation.Passkey;
        passkey.Name = string.IsNullOrWhiteSpace(body!.Name) ? "Passkey" : body.Name.Trim()[..Math.Min(body.Name.Trim().Length, 60)];
        // Use the code up before the passkey is stored, so one code cannot add passkeys from two browsers at once.
        if (!await invites.TryMarkUsedAsync(invite))
            return new JsonResult(new { error = "Code wurde schon benutzt." }) { StatusCode = 400 };
        var added = await signIn.UserManager.AddOrUpdatePasskeyAsync(user, passkey);
        if (!added.Succeeded) return new JsonResult(new { error = string.Join("; ", added.Errors.Select(e => e.Description)) }) { StatusCode = 400 };

        Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/Enroll" });
        await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: "passkey");
        await audit.WriteAsync("passkey-add", true, detail: $"{passkey.Name} (Einmal-Code)", user: user.UserName);
        return new JsonResult(new { redirect = "/" });
    }

    private async Task<InviteCode?> FromCookieAsync()
    {
        if (!Request.Cookies.TryGetValue(CookieName, out var value)) return null;
        try
        {
            return Guid.TryParse(Protector.Unprotect(value), out var id) ? await invites.FindValidByIdAsync(id) : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
