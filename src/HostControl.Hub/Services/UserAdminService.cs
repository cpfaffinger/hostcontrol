using HostControl.Hub.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

/// <summary>User administration shared by the users page and the API, so both keep the same rules.</summary>
public sealed class UserAdminService(HubDbContext db, UserManager<HubUser> users, ILogger<UserAdminService> log)
{
    public sealed record UserRow(string Id, string Name, string Role, int Passkeys, DateTimeOffset CreatedAt, DateTimeOffset? OpenCodeUntil);

    /// <summary>
    /// Changed: somebody else changed or deleted the user at the same moment, nothing is certain about this change.
    /// RaiseForbidden: the caller may not give anybody more rights.
    /// </summary>
    public enum Refusal { None, Self, LastAdmin, InvalidRole, Changed, RaiseForbidden }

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
            Roles.Highest(roleOf.Where(r => r.UserId == u.Id).Select(r => r.Name!)),
            passkeys.FirstOrDefault(p => p.Key == u.Id)?.Count ?? 0, u.CreatedAt,
            codes.FirstOrDefault(c => c.Key == u.Id)?.Until)).ToList();
    }

    /// <summary>By id or by user name.</summary>
    public async Task<HubUser?> FindAsync(string idOrName) =>
        await users.FindByIdAsync(idOrName) ?? await users.FindByNameAsync(idOrName);

    /// <summary>The user's role now.</summary>
    public async Task<string> RoleOfAsync(HubUser user) => Roles.Highest(await users.GetRolesAsync(user));

    /// <summary>Changes the role. Nobody changes their own role, and the last admin stays admin.</summary>
    /// <param name="mayRaise">False: refuse a role above viewer that is higher than the user's current one.</param>
    public async Task<Refusal> SetRoleAsync(string actorId, HubUser user, string role, bool mayRaise = true)
    {
        if (!Roles.IsValid(role)) return Refusal.InvalidRole;
        return await ChangeAsync(actorId, user, async u =>
        {
            var current = await RoleOfAsync(u);
            if (!mayRaise && Roles.Rank(role) > Roles.Rank(current)) return (Refusal.RaiseForbidden, null);
            if (role != Roles.Admin && current == Roles.Admin && (await users.GetUsersInRoleAsync(Roles.Admin)).Count <= 1) return (Refusal.LastAdmin, null);
            return (Refusal.None, await Roles.SetAsync(users, u, role));
        });
    }

    /// <summary>Deletes the user with passkeys, codes and API tokens; never the acting user.</summary>
    public Task<Refusal> DeleteAsync(string actorId, HubUser user) => ChangeAsync(actorId, user, async u =>
        await users.IsInRoleAsync(u, Roles.Admin) && (await users.GetUsersInRoleAsync(Roles.Admin)).Count <= 1
            ? (Refusal.LastAdmin, null)
            : (Refusal.None, await users.DeleteAsync(u)));

    /// <summary>
    /// Ends every session of the user, on all devices: a session is nothing but its cookie, and that is only valid with
    /// the security stamp it was made with. False: the database refused it.
    /// </summary>
    public async Task<bool> EndSessionsAsync(HubUser user) =>
        await ChangeAsync(null, user, async u => (Refusal.None, await users.UpdateSecurityStampAsync(u))) == Refusal.None;

    /// <summary>Removes a passkey and ends every session of the user: whoever has the lost device must lose its open session too.</summary>
    public async Task<bool> RemovePasskeyAsync(HubUser user, byte[] credentialId) =>
        await ChangeAsync(null, user, async u =>
        {
            var removed = await users.RemovePasskeyAsync(u, credentialId);
            return (Refusal.None, removed.Succeeded ? await users.UpdateSecurityStampAsync(u) : removed);
        }) == Refusal.None;

    /// <summary>
    /// Runs one change under the lock, with the user as they are in the database now: what the caller loaded can be
    /// outdated, and the database refuses to save over a newer version. A refused save is tried once more.
    /// </summary>
    /// <param name="actorId">Who must not be the user; null for what users do to themselves.</param>
    private async Task<Refusal> ChangeAsync(string? actorId, HubUser user, Func<HubUser, Task<(Refusal Refusal, IdentityResult? Result)>> change)
    {
        if (user.Id == actorId) return Refusal.Self;
        await AdminChange.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                db.ChangeTracker.Clear();
                if (await users.FindByIdAsync(user.Id) is not { } fresh) return Refusal.Changed;
                var (refusal, result) = await change(fresh);
                if (refusal != Refusal.None || result!.Succeeded) return refusal;
                log.LogWarning("change of user {User} refused by the database (attempt {Attempt}): {Errors}", user.UserName, attempt,
                    string.Join("; ", result.Errors.Select(e => e.Code)));
                if (attempt == 2)
                {
                    // Nothing of it may be saved with the audit entry the caller writes next.
                    db.ChangeTracker.Clear();
                    return Refusal.Changed;
                }
            }
        }
        finally
        {
            AdminChange.Release();
        }
    }
}
