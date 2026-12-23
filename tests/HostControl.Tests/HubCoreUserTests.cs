using System.Net;
using System.Net.Http.Json;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>User administration says what really happened (F66, F72).</summary>
public sealed class HubCoreUserTests : IAsyncLifetime
{
    private HubCoreHarness _h = null!;

    public async Task InitializeAsync() => _h = await HubCoreHarness.StartAsync();
    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<string> RoleAsync(string name)
    {
        await using var scope = _h.Hub.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        return await ApiTokenService.RoleOfAsync(db, (await db.Users.SingleAsync(u => u.UserName == name)).Id);
    }

    /// <summary>Loads the user, lets somebody else change them, and only then runs the change with what was loaded.</summary>
    private async Task<UserAdminService.Refusal> WithOutdatedUserAsync(string name, Func<UserAdminService, HubUser, Task<UserAdminService.Refusal>> change)
    {
        await using var scope = _h.Hub.Services.CreateAsyncScope();
        var admin = scope.ServiceProvider.GetRequiredService<UserAdminService>();
        var user = (await admin.FindAsync(name))!;
        await using (var other = _h.Hub.Services.CreateAsyncScope())
        {
            var users = other.ServiceProvider.GetRequiredService<UserManager<HubUser>>();
            Assert.True((await users.UpdateSecurityStampAsync((await users.FindByNameAsync(name))!)).Succeeded);
        }
        return await change(admin, user);
    }

    [Fact]
    public async Task A_user_changed_meanwhile_is_loaded_again_before_the_change()
    {
        Assert.Equal(UserAdminService.Refusal.None, await WithOutdatedUserAsync("vic", (a, u) => a.SetRoleAsync("someone", u, Roles.Operator)));
        Assert.Equal(Roles.Operator, await RoleAsync("vic"));
        Assert.Equal(UserAdminService.Refusal.None, await WithOutdatedUserAsync("vic", (a, u) => a.DeleteAsync("someone", u)));
        Assert.False(await _h.DbAsync(db => db.Users.AnyAsync(u => u.UserName == "vic")));
    }

    [Fact]
    public async Task A_change_the_database_refuses_is_not_reported_as_done()
    {
        var http = await _h.ApiAsync("alice", ApiScopes.UsersWrite, ApiScopes.ProductionControl);
        _h.OnSaving = db =>
        {
            if (db.ChangeTracker.Entries<HubUser>().Any(e => e.State is EntityState.Modified or EntityState.Deleted)) throw new DbUpdateConcurrencyException("changed");
        };
        var role = await http.PutAsJsonAsync("users/vic/role", new ApiRoleRequest(Roles.Operator));
        Assert.Equal(HttpStatusCode.Conflict, role.StatusCode);
        Assert.Contains("vic", await HubCoreHarness.ErrorOf(role));
        Assert.Equal(HttpStatusCode.Conflict, (await http.DeleteAsync("users/olga")).StatusCode);
        _h.OnSaving = null;
        Assert.Equal((Roles.Viewer, Roles.Operator), (await RoleAsync("vic"), await RoleAsync("olga")));
        Assert.False(Assert.Single(await _h.AuditAsync("user-role")).Success);
        Assert.False(Assert.Single(await _h.AuditAsync("user-delete")).Success);
    }

    [Fact]
    public async Task A_code_for_an_existing_user_shows_their_real_role()
    {
        var http = await _h.ApiAsync("alice", ApiScopes.UsersWrite, ApiScopes.ProductionControl);
        var other = await http.PostAsJsonAsync("users", new ApiInviteRequest("vic", Roles.Admin));
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Contains("viewer", await HubCoreHarness.ErrorOf(other));
        Assert.Empty(await _h.AuditAsync("user-invite"));
        Assert.Equal(0, await _h.DbAsync(db => db.InviteCodes.CountAsync()));

        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("users", new ApiInviteRequest("alice"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("users", new ApiInviteRequest("vic", Roles.Viewer))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("users", new ApiInviteRequest("nina", Roles.Operator))).StatusCode);
        // The command line gives new users the role admin, but does not make vic one.
        Assert.Equal(0, await HostControl.Hub.Cli.AdminAsync(_h.Hub.Services, ["invite", "vic"]));
        Assert.Equal(Roles.Viewer, await RoleAsync("vic"));
        Assert.Equal(["alice (bestehend, admin)", "vic (bestehend, viewer)", "nina (operator)", "vic (bestehend, viewer)"], (await _h.AuditAsync("user-invite")).Select(a => a.Detail));
    }

    [Fact]
    public async Task The_users_page_does_not_claim_a_role_it_did_not_give()
    {
        var alice = await _h.BrowserAsync("alice");
        var r = await HubCoreHarness.PostAsync(alice, "/Users", "/Users?handler=Invite", new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "vic", ["role"] = "admin" }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("vic (bestehend, viewer)", Assert.Single(await _h.AuditAsync("user-invite")).Detail);
        Assert.Contains("vic gibt es schon und bleibt Leser", WebUtility.HtmlDecode(await alice.GetStringAsync("/Users")));
    }
}
