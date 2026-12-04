using HostControl.Hub.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

/// <summary>User administration shared by the users page and the API, so both keep the same rules.</summary>
public sealed class UserAdminService(HubDbContext db, UserManager<HubUser> users)
{
    public sealed record UserRow(string Id, string Name, string Role, int Passkeys, DateTimeOffset CreatedAt, DateTimeOffset? OpenCodeUntil);

    public enum Refusal { None, Self, LastAdmin, InvalidRole }

    // One change at a time: two admins demoting each other at the same moment would both see "another admin is
    // left" and leave none. The hub runs as a single process, so a process-wide lock is enough.
    private static readonly SemaphoreSlim AdminChange = new(1, 1);

    public async Task<List<UserRow>> ListAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var list = await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync();
        var passkeys = await db.Set<IdentityUserPasskey<string>>().GroupBy(p => p.UserId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var codes = await db.InviteCodes.Where(i => i.UsedAt == null && i.ExpiresAt > now)
            .GroupBy(i => i.UserId).Select(g => new { g.Key, Until = g.Max(i => i.ExpiresAt) }).ToListAsync();
        var roleOf = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id select new { ur.UserId, r.Name }).ToListAsync();
        return list.Select(u => new UserRow(u.Id, u.UserName!,
            Pick(roleOf.Where(r => r.UserId == u.Id).Select(r => r.Name!)),
            passkeys.FirstOrDefault(p => p.Key == u.Id)?.Count ?? 0, u.CreatedAt,
            codes.FirstOrDefault(c => c.Key == u.Id)?.Until)).ToList();
    }

    private static string Pick(IEnumerable<string> roles)
    {
        var set = roles.ToHashSet();
        return set.Contains(Roles.Admin) ? Roles.Admin : set.Contains(Roles.Operator) ? Roles.Operator : Roles.Viewer;
    }

    /// <summary>By id or by user name.</summary>
    public async Task<HubUser?> FindAsync(string idOrName) =>
        await users.FindByIdAsync(idOrName) ?? await users.FindByNameAsync(idOrName);

    /// <summary>Changes the role. Nobody changes their own role, and the last admin stays admin.</summary>
    public async Task<Refusal> SetRoleAsync(string actorId, HubUser user, string role)
    {
        if (!Roles.IsValid(role)) return Refusal.InvalidRole;
        if (user.Id == actorId) return Refusal.Self;
        await AdminChange.WaitAsync();
        try
        {
            if (role != Roles.Admin && await users.IsInRoleAsync(user, Roles.Admin) && (await users.GetUsersInRoleAsync(Roles.Admin)).Count <= 1)
                return Refusal.LastAdmin;
            await Roles.SetAsync(users, user, role);
            return Refusal.None;
        }
        finally
        {
            AdminChange.Release();
        }
    }

    /// <summary>Deletes the user with passkeys, codes and API tokens; never the acting user.</summary>
    public async Task<Refusal> DeleteAsync(string actorId, HubUser user)
    {
        if (user.Id == actorId) return Refusal.Self;
        await AdminChange.WaitAsync();
        try
        {
            if (await users.IsInRoleAsync(user, Roles.Admin) && (await users.GetUsersInRoleAsync(Roles.Admin)).Count <= 1) return Refusal.LastAdmin;
            await users.DeleteAsync(user);
            return Refusal.None;
        }
        finally
        {
            AdminChange.Release();
        }
    }
}
