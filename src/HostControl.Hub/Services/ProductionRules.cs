using HostControl.Hub.Data;

namespace HostControl.Hub.Services;

/// <summary>
/// Production protection in the hub. The agent protects dockerweb stages with profile prd itself; a server marked
/// as production gets the same rules for all its units (also compose projects), enforced here for UI and API.
/// </summary>
public static class ProductionRules
{
    public enum Refusal { None, DeleteForbidden, NeedsConfirmation }

    public static bool IsProduction(Server server, string? profile) => server.Production || profile == "prd";

    /// <summary>Actions that need the unit name as confirmation on a production unit.</summary>
    public static bool NeedsConfirmation(string action) => action is "stop" or "restart" or "backup-restore" or "image-update" or "compose-update";

    /// <summary>The hub's own check for units on a production server; <paramref name="action"/> as the agent names it (backup-save, ...).</summary>
    public static Refusal Check(Server server, string unitName, string action, string? confirm)
    {
        if (!server.Production) return Refusal.None;
        if (action == "backup-delete") return Refusal.DeleteForbidden;
        return NeedsConfirmation(action) && confirm?.Trim() != unitName ? Refusal.NeedsConfirmation : Refusal.None;
    }
}
