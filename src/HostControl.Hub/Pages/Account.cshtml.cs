using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages;

public sealed class AccountModel(UserManager<HubUser> users, SignInManager<HubUser> signIn, AuditService audit) : PageModel
{
    public IList<UserPasskeyInfo> Passkeys { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var user = await users.GetUserAsync(User) ?? throw new InvalidOperationException("no user");
        Passkeys = (await users.GetPasskeysAsync(user)).OrderBy(p => p.CreatedAt).ToList();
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

    public async Task<IActionResult> OnPostRegisterAsync([FromBody] PasskeyPost body)
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        var attestation = await signIn.PerformPasskeyAttestationAsync(body.Credential);
        if (!attestation.Succeeded)
        {
            await audit.WriteAsync("passkey-add", false, detail: attestation.Failure?.Message);
            return new JsonResult(new { error = "Passkey konnte nicht registriert werden." }) { StatusCode = 400 };
        }
        var passkey = attestation.Passkey;
        var name = body.Name?.Trim();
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
        await users.RemovePasskeyAsync(user, credentialId);
        await audit.WriteAsync("passkey-delete", true, detail: passkey.Name);
        TempData["Flash"] = $"Passkey „{passkey.Name}“ gelöscht.";
        return RedirectToPage();
    }
}
