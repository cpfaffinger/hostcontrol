using System.Data;
using System.Data.Common;
using HostControl.Hub.Data;
using HostControl.Hub.Pages;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;

namespace HostControl.Tests;

/// <summary>
/// The other tests run on a database in memory, which executes any query. Here the queries of sign-in, enrollment and
/// the audit log are translated for PostgreSQL as in the real hub; one that cannot be translated throws before it would
/// be sent. Nothing is connected.
/// </summary>
public sealed class HubCoreQueryTests
{
    [Fact]
    public async Task Queries_of_sign_in_and_log_can_be_translated_for_postgres()
    {
        var sent = new Recorder();
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddDbContext<HubDbContext>(o => o.UseNpgsql("Host=nowhere.invalid").AddInterceptors(sent));
        s.AddHttpContextAccessor();
        s.AddOptions<HubOptions>();
        s.AddDataProtection();
        s.AddSingleton<HubKeyService>();
        s.AddScoped<AuditService>();
        s.AddScoped<ServerService>();
        s.AddSingleton<JobAuditTracker>();
        s.AddSingleton<IHostApplicationLifetime, ApplicationLifetime>();
        s.AddSingleton<UnitCache>();
        s.AddSingleton<JobFollower>();
        await using var hub = s.BuildServiceProvider();
        await using var scope = hub.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        List<string> Sent()
        {
            var commands = sent.Commands.ToList();
            sent.Commands.Clear();
            return commands;
        }

        await new AuditModel(db) { UserFilter = "alice", ServerFilter = "web1", UnitFilter = "shop", ActionFilter = "backup-", Before = 900 }.OnGetAsync();
        var page = Assert.Single(Sent());
        Assert.Equal(3, page.Split(" LIKE ").Length - 1); // the user's tokens, the unit's name, the start of the action
        Assert.Contains("\"Id\" < @", page);

        // A failed sign-in: the attempts of the last hour, the old ones to remove, then the entry (its id does not come back here).
        await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            scope.ServiceProvider.GetRequiredService<AuditService>().WriteAnonymousFailureAsync("login", "passkey not accepted"));
        var failure = Sent();
        Assert.Equal(3, failure.Count);
        Assert.Contains("NOT (a.\"Success\")", failure[1]);
        Assert.StartsWith("INSERT INTO audit", failure[2]);
        db.ChangeTracker.Clear();

        Assert.Null(await scope.ServiceProvider.GetRequiredService<ServerService>().EnrollAsync(new EnrollRequest("token", "web1", "linux", "x64", "1", "")));
        Assert.Contains("\"UsedAt\" >", Assert.Single(Sent()));

        await hub.GetRequiredService<JobFollower>().ResumeAsync(default);
        Assert.Contains("LIKE 'job %'", Sent()[0]);
    }

    /// <summary>Takes the place of the connection: every query has an empty result.</summary>
    private sealed class Recorder : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public List<string> Commands { get; } = [];

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken ct = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(new DataTable().CreateDataReader()));
        }
    }
}
