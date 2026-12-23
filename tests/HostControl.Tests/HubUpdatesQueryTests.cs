using System.Data;
using System.Data.Common;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>
/// The other tests run on a database in memory, which executes any query. Here the services' queries are translated for
/// PostgreSQL as in the real hub; a query that cannot be translated throws before it would be sent. Nothing is connected.
/// </summary>
public sealed class HubUpdatesQueryTests : HubUpdatesWorld
{
    private readonly Recorder _sent = new();

    [Fact]
    public async Task Queries_of_the_update_services_can_be_translated_for_postgres()
    {
        Database = o => o.UseNpgsql("Host=nowhere.invalid").AddInterceptors(_sent);
        var hub = await HubAsync(OpenWindow());
        var images = hub.GetRequiredService<ImageService>();
        await images.LoadProofsAsync(default);
        await images.RestoreFailedAsync(default);
        await images.ResumeAsync(default);
        await hub.GetRequiredService<ComposeService>().ResumeAsync(default);
        await hub.GetRequiredService<AgentUpdater>().RestoreAsync(default);
        await hub.GetRequiredService<AgentAutoUpdateService>().RunOnceAsync(update: true, default);
        await RoundAsync(hub);
        await RoundAsync(hub, () => DateTimeOffset.UtcNow.AddHours(3)); // outside the window: the mail about failures
        // The last failure per stage (history), the updates of the night (mail) and, once that one was sent, the servers.
        Assert.Contains(_sent.Commands, c => c.Contains("GROUP BY", StringComparison.Ordinal) && c.Contains("max(", StringComparison.Ordinal));
        Assert.Contains("\"StartedAt\" > @since", _sent.Commands[^2]);
        Assert.Contains("FROM servers", _sent.Commands[^1]);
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
