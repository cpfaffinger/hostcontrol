using System.Security.Claims;
using HostControl.Hub.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

/// <summary>
/// Three fixed roles. admin: everything incl. users and servers; operator: unit actions (start/stop/backups);
/// viewer: read only. Checked in the hub; the agent additionally enforces its own production rules.
/// </summary>
public static class Roles
{
    public const string Admin = "admin";
    public const string Operator = "operator";
    public const string Viewer = "viewer";
    public const string AdminPolicy = "admin";

    public static readonly string[] All = [Admin, Operator, Viewer];

    public static bool IsValid(string? role) => role is not null && All.Contains(role);

    public static bool IsAdmin(ClaimsPrincipal user) => user.IsInRole(Admin);

    public static bool CanOperate(ClaimsPrincipal user) => user.IsInRole(Admin) || user.IsInRole(Operator);

    public static string Of(ClaimsPrincipal user) => IsAdmin(user) ? Admin : user.IsInRole(Operator) ? Operator : Viewer;

    /// <summary>Order of the roles: a higher number may do everything a lower one may.</summary>
    public static int Rank(string? role) => role switch { Admin => 2, Operator => 1, _ => 0 };

    /// <summary>The role that counts for a user (one, normally); viewer without any.</summary>
    public static string Highest(IEnumerable<string> roles) => roles.Append(Viewer).MaxBy(Rank)!;

    public static string Label(ClaimsPrincipal user) => Label(Of(user));

    public static string Label(string role) => role switch
    {
        Admin => "Admin",
        Operator => "Operator",
        _ => "Leser",
    };

    public static string Describe(string role) => role switch
    {
        Admin => "Alles, dazu Benutzer, Rollen und Server verwalten",
        Operator => "Starten, stoppen, Backups speichern und wiederherstellen",
        _ => "Übersicht, Logs und Protokoll ansehen",
    };

    /// <summary>Creates the roles; users without a role become viewers; if there is no admin, the oldest user becomes one.</summary>
    public static async Task EnsureAsync(IServiceProvider services)
    {
        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        var users = services.GetRequiredService<UserManager<HubUser>>();
        foreach (var role in All)
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole(role));

        var all = await users.Users.OrderBy(u => u.CreatedAt).ToListAsync();
        foreach (var user in all)
            if ((await users.GetRolesAsync(user)).Count == 0)
                await users.AddToRoleAsync(user, all.Count > 0 && user.Id == all[0].Id ? Admin : Viewer);

        if (all.Count > 0 && (await users.GetUsersInRoleAsync(Admin)).Count == 0)
            await SetAsync(users, all[0], Admin);
    }

    /// <summary>
    /// Replaces the user's role; their sessions end so the new role applies at the next sign-in. Stops at the first
    /// step the database refuses (somebody else changed the user meanwhile) and returns its result; calling it again
    /// with the user loaded afresh finishes the change.
    /// </summary>
    public static async Task<IdentityResult> SetAsync(UserManager<HubUser> users, HubUser user, string role)
    {
        var current = await users.GetRolesAsync(user);
        if (current.Count == 1 && current[0] == role) return IdentityResult.Success;
        // The new role before the old one goes, so that a change that stops halfway leaves no user without a role.
        var result = await users.UpdateSecurityStampAsync(user);
        if (result.Succeeded && !current.Contains(role)) result = await users.AddToRoleAsync(user, role);
        if (result.Succeeded && current.Any(r => r != role)) result = await users.RemoveFromRolesAsync(user, current.Where(r => r != role));
        return result;
    }
}
