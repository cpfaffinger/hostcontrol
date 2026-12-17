using HostControl.Hub.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages;

/// <summary>The hub's settings (admin only, convention in Program.cs); stored in the database by <see cref="SettingsStore"/>.</summary>
public sealed class SettingsModel(SettingsStore store, MailService mail, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();
    private Dictionary<string, string?>? _posted;

    public string PublicUrl => options.Value.PublicBase;
    public string? MailProblem => mail.Problem;
    public string MailRelay => mail.Describe();
    public IReadOnlyList<string> MailRecipients => mail.Recipients;

    public IEnumerable<SettingDef> In(string section) => SettingsStore.All.Where(d => d.Section == section);

    public string Value(SettingDef d) => _posted is not null && d.Type != SettingType.Secret ? _posted.GetValueOrDefault(d.Key) ?? "" : store.Value(d);

    public bool Checked(SettingDef d) => Value(d) == "true";

    public bool HasSecret(SettingDef d) => store.HasSecret(d);

    public string? Error(SettingDef d) => Errors.GetValueOrDefault(d.Key);

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var input = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var def in SettingsStore.All)
        {
            if (def.Type == SettingType.Bool) input[def.Key] = Request.Form.ContainsKey(def.Key) ? "true" : "false";
            else if (Request.Form.TryGetValue(def.Key, out var v)) input[def.Key] = v.ToString();
        }
        var clear = Request.Form["clear"].OfType<string>().ToHashSet(StringComparer.Ordinal);
        var (changed, errors) = await store.SaveAsync(input, clear, User.Identity?.Name, HttpContext.RequestAborted);
        if (errors.Count > 0)
        {
            Errors = errors;
            _posted = input;
            TempData["FlashError"] = errors.Count == 1 ? "Eine Angabe ist ungültig – nichts gespeichert." : $"{errors.Count} Angaben sind ungültig – nichts gespeichert.";
            return Page();
        }
        if (changed.Count == 0)
        {
            TempData["Flash"] = "Nichts geändert.";
            return RedirectToPage();
        }
        await audit.WriteAsync("settings", true, detail: store.Describe(changed));
        TempData["Flash"] = changed.Count == 1 ? "Einstellung gespeichert, gilt sofort." : $"{changed.Count} Einstellungen gespeichert, gelten sofort.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestMailAsync(string? to)
    {
        IReadOnlyList<string> recipients = string.IsNullOrWhiteSpace(to) ? mail.Recipients : MailOptions.SplitAddresses(to);
        try
        {
            var (subject, html, text) = ImageLagAlerts.Example(options.Value, DateTimeOffset.UtcNow);
            await mail.SendAsync(recipients, subject, html, text, HttpContext.RequestAborted);
            await audit.WriteAsync("mail-test", true, detail: string.Join(", ", recipients));
            TempData["Flash"] = $"Testmail an {string.Join(", ", recipients)} verschickt.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await audit.WriteAsync("mail-test", false, detail: $"{string.Join(", ", recipients)}: {ex.Message}");
            TempData["FlashError"] = $"Testmail nicht verschickt: {ex.Message}";
        }
        return RedirectToPage(null, null, "mail");
    }
}
