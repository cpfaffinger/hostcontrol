using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages;

public sealed class AccountModel(UserManager<HubUser> users, SignInManager<HubUser> signIn, AuditService audit, InviteService invites, UserAdminService admin,
    Microsoft.Extensions.Options.IOptions<HubOptions> options) : PageModel
{
    public sealed record CodeView(string Code, DateTimeOffset ExpiresAt);

    public IList<UserPasskeyInfo> Passkeys { get; private set; } = [];
    public CodeView? DeviceCode { get; private set; }
    public string LoginUrl => options.Value.PublicBase + "/Login";

    public async Task OnGetAsync()
    {
        var user = await users.GetUserAsync(User) ?? throw new InvalidOperationException("no user");
        Passkeys = (await users.GetPasskeysAsync(user)).OrderBy(p => p.CreatedAt).ToList();
        if (TempData["DeviceCode"] is string packed && packed.Split('|') is [var code, var until] && DateTimeOffset.TryParse(until, out var at))
            DeviceCode = new CodeView(code, at);
    }

    public async Task<IActionResult> OnPostDeviceCodeAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        var created = await invites.CreateDeviceCodeAsync(user);
        await audit.WriteAsync("device-code", true);
        TempData["DeviceCode"] = $"{Secrets.FormatCode(created.Code)}|{created.ExpiresAt:O}";
        return RedirectToPage(null, null, "device");
    }

    public async Task<IActionResult> OnPostOptionsAsync()
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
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
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        PasskeyAttestationResult attestation;
        try
        {
            attestation = await signIn.PerformPasskeyAttestationAsync(body?.Credential!);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            await audit.WriteAsync("passkey-add", false, detail: "Anfrage abgelaufen oder unvollständig");
            return PasskeyAnswers.Expired();
        }
        if (!attestation.Succeeded)
        {
            await audit.WriteAsync("passkey-add", false, detail: attestation.Failure?.Message);
            return new JsonResult(new { error = "Passkey konnte nicht registriert werden." }) { StatusCode = 400 };
        }
        var passkey = attestation.Passkey;
        var name = body!.Name?.Trim();
        passkey.Name = string.IsNullOrEmpty(name) ? "Passkey" : name[..Math.Min(name.Length, 60)];
        var result = await users.AddOrUpdatePasskeyAsync(user, passkey);
        if (!result.Succeeded) return new JsonResult(new { error = string.Join("; ", result.Errors.Select(e => e.Description)) }) { StatusCode = 400 };
        await audit.WriteAsync("passkey-add", true, detail: passkey.Name);
        TempData["Flash"] = $"Passkey „{passkey.Name}“ hinzugefügt.";
        return new JsonResult(new { redirect = "/Account" });
    }

    public async Task<IActionResult> OnPostDeleteAsync(string id)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        var all = await users.GetPasskeysAsync(user);
        byte[] credentialId;
        try { credentialId = Convert.FromBase64String(id); } catch (FormatException) { return BadRequest(); }
        var passkey = all.FirstOrDefault(p => p.CredentialId.AsSpan().SequenceEqual(credentialId));
        if (passkey is null) return RedirectToPage();
        if (all.Count <= 1)
        {
            TempData["FlashError"] = "Der letzte Passkey kann nicht gelöscht werden.";
            return RedirectToPage();
        }
        if (await admin.RemovePasskeyAsync(user, credentialId))
        {
            // This session too has ended; it goes on with a new cookie.
            if (await users.GetUserAsync(User) is { } fresh) await signIn.RefreshSignInAsync(fresh);
            await audit.WriteAsync("passkey-delete", true, detail: passkey.Name);
            TempData["Flash"] = $"Passkey „{passkey.Name}“ entfernt. Alle anderen Sitzungen deines Kontos sind beendet.";
            return RedirectToPage();
        }
        var removed = (await users.GetPasskeysAsync(user)).All(p => !p.CredentialId.AsSpan().SequenceEqual(credentialId));
        await audit.WriteAsync("passkey-delete", false, detail: $"{passkey.Name}: {(removed ? "entfernt, aber andere Sitzungen nicht beendet" : "nicht entfernt")}");
        TempData["FlashError"] = removed
            ? $"Passkey „{passkey.Name}“ entfernt, aber andere Sitzungen sind noch offen: einmal abmelden beendet sie."
            : $"Passkey „{passkey.Name}“ wurde nicht entfernt, bitte erneut versuchen.";
        return RedirectToPage();
    }
}
