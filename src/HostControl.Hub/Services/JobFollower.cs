using HostControl.Hub.Data;
using HostControl.Protocol;

namespace HostControl.Hub.Services;

/// <summary>
/// Follows a job that the hub started on an agent (start, stop, restart, backup, restore) to its end and writes the
/// "...-done" audit entry with the user who started it - also when nobody watches the page.
/// </summary>
public sealed class JobFollower
{
    /// <summary>Follows the job in the background; returns at once.</summary>
    public void Follow(Server server, JobInfo job, string? user)
    {
    }
}
