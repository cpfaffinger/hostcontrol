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

    /// <summary>Replaces the user's role; their sessions end so the new role applies at the next sign-in.</summary>
    public static async Task SetAsync(UserManager<HubUser> users, HubUser user, string role)
    {
        var current = await users.GetRolesAsync(user);
        if (current.Count == 1 && current[0] == role) return;
        if (current.Count > 0) await users.RemoveFromRolesAsync(user, current);
        await users.AddToRoleAsync(user, role);
        await users.UpdateSecurityStampAsync(user);
    }
}
