using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HostControl.Hub.Data;
using HostControl.Protocol;

namespace HostControl.Hub.Services;

/// <param name="Status">
/// The agent's own HTTP status, proven by its signature; <see cref="NotFromAgent"/> for an answer that is not the
/// agent's (a proxy, a rejected request), 0 when nothing answered.
/// </param>
public sealed record AgentResult<T>(bool Ok, int Status, T? Value, string? Error)
{
    public const int NotFromAgent = StatusCodes.Status502BadGateway;

    public static AgentResult<T> Fail(int status, string error) => new(false, status, default, error);
}

/// <summary>Calls an agent: signs each request with the hub key and accepts only responses signed with the pinned agent key.</summary>
public sealed class AgentClient(IHttpClientFactory httpFactory, IHubSigningKey keys, ILogger<AgentClient> log)
{
    public const string HttpClientName = "agent";

    public Task<AgentResult<T>> GetAsync<T>(Server server, string path, JsonTypeInfo<T> type, CancellationToken ct) =>
        SendAsync(server, HttpMethod.Get, path, (byte[]?)null, type, ct);

    public Task<AgentResult<T>> SendAsync<T>(Server server, HttpMethod method, string path, ActionRequest? body, JsonTypeInfo<T> type, CancellationToken ct) =>
        SendAsync(server, method, path, body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, ProtocolJson.Default.ActionRequest), type, ct);

    /// <summary>Orders the image update of a dockerweb stage (see ImageService); answers with the job.</summary>
    public Task<AgentResult<JobInfo>> OrderImageUpdateAsync(Server server, string stage, ImageUpdateRequest request, CancellationToken ct) =>
        SendAsync(server, HttpMethod.Post, $"v1/units/{UnitKinds.Dockerweb}/{Uri.EscapeDataString(stage)}/image-update",
            JsonSerializer.SerializeToUtf8Bytes(request, ProtocolJson.Default.ImageUpdateRequest), ProtocolJson.Default.JobInfo, ct);

    /// <summary>Orders the update of a compose project (see ComposeService); answers with the job.</summary>
    public Task<AgentResult<JobInfo>> OrderComposeUpdateAsync(Server server, string project, ComposeUpdateRequest request, CancellationToken ct) =>
        SendAsync(server, HttpMethod.Post, $"v1/units/{UnitKinds.Compose}/{Uri.EscapeDataString(project)}/compose-update",
            JsonSerializer.SerializeToUtf8Bytes(request, ProtocolJson.Default.ComposeUpdateRequest), ProtocolJson.Default.JobInfo, ct);

    /// <summary>Orders the agent to replace itself with the program that has this SHA-256; answers with the update job.</summary>
    public Task<AgentResult<JobInfo>> OrderUpdateAsync(Server server, string sha256, CancellationToken ct) =>
        SendAsync(server, HttpMethod.Post, "v1/agent/update",
            JsonSerializer.SerializeToUtf8Bytes(new UpdateRequest(sha256), ProtocolJson.Default.UpdateRequest), ProtocolJson.Default.JobInfo, ct);

    /// <summary>Replaces the monitor settings of the agent; answers with its new status (400 when the agent refuses them).</summary>
    public Task<AgentResult<MonitorStatus>> SetMonitorAsync(Server server, MonitorSettings settings, CancellationToken ct) =>
        SendAsync(server, HttpMethod.Put, "v1/monitor",
            JsonSerializer.SerializeToUtf8Bytes(settings, ProtocolJson.Default.MonitorSettings), ProtocolJson.Default.MonitorStatus, ct);

    /// <summary>Lets the agent send a test mail through its sendmail (to the configured recipients, or <paramref name="to"/>).</summary>
    public Task<AgentResult<ErrorResult>> TestMailAsync(Server server, string? to, CancellationToken ct) =>
        SendAsync(server, HttpMethod.Post, "v1/monitor/test-mail",
            JsonSerializer.SerializeToUtf8Bytes(new MailTestRequest(to), ProtocolJson.Default.MailTestRequest), ProtocolJson.Default.ErrorResult, ct);

    private async Task<AgentResult<T>> SendAsync<T>(Server server, HttpMethod method, string path, byte[]? body, JsonTypeInfo<T> type, CancellationToken ct)
    {
        if (server.AgentPublicKeyPem is null) return AgentResult<T>.Fail(0, "server is not enrolled yet");
        // An order is not cut short because the browser that gave it leaves: the agent may already carry it out, and
        // its answer belongs into the audit log. The client's timeout still ends it.
        if (method != HttpMethod.Get) ct = CancellationToken.None;

        var (hubKey, keyId) = await keys.ActiveAsync(ct);
        var uri = new Uri(new Uri(server.AgentUrl.TrimEnd('/') + "/"), path.TrimStart('/'));
        var bytes = body ?? [];
        var nonce = Signing.NewNonce();
        var ts = Signing.Now();

        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        var canonical = Signing.CanonicalRequest(method.Method, uri.PathAndQuery, ts, nonce, server.Id.ToString(), bytes);
        request.Headers.Add(Signing.HeaderKeyId, keyId);
        request.Headers.Add(Signing.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(Signing.HeaderNonce, nonce);
        request.Headers.Add(Signing.HeaderSignature, Signing.Sign(hubKey, canonical));

        HttpResponseMessage response;
        byte[] payload;
        try
        {
            var http = httpFactory.CreateClient(HttpClientName);
            response = await http.SendAsync(request, ct);
            payload = await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // The caller gave up (a closed browser tab): that says nothing about the agent, and callers keep a result
            // for everybody.
            ct.ThrowIfCancellationRequested();
            log.LogWarning("agent {Server}: {Method} {Path} failed: {Message}", server.Name, method, path, ex.Message);
            return AgentResult<T>.Fail(0, ex is TaskCanceledException ? "agent did not answer in time" : $"agent unreachable: {ex.Message}");
        }

        var status = (int)response.StatusCode;
        if (!VerifyResponse(server, response, nonce, payload, out var why))
        {
            // Unsigned answers come from the proxy or from a rejected request; show their text, never trust their data.
            // Nor their status: a proxy's 404 would read as "the agent does not know this job".
            var text = TryError(payload) is { } error ? $"{error} (HTTP {status})" : $"HTTP {status}, not from the agent";
            log.LogWarning("agent {Server}: {Method} {Path} unsigned/invalid response ({Why}): {Text}", server.Name, method, path, why, text);
            return AgentResult<T>.Fail(AgentResult<T>.NotFromAgent, status is >= 200 and < 300 ? $"response signature invalid ({why})" : text);
        }

        if (status is < 200 or >= 300) return AgentResult<T>.Fail(status, TryError(payload) ?? $"HTTP {status}");
        try
        {
            return new AgentResult<T>(true, status, JsonSerializer.Deserialize(payload, type), null);
        }
        catch (JsonException ex)
        {
            return AgentResult<T>.Fail(status, "invalid agent response: " + ex.Message);
        }
    }

    private static bool VerifyResponse(Server server, HttpResponseMessage response, string nonce, byte[] payload, out string why)
    {
        why = "";
        if (!response.Headers.TryGetValues(Signing.HeaderSignature, out var sigs) ||
            !response.Headers.TryGetValues(Signing.HeaderTimestamp, out var tss) ||
            !long.TryParse(tss.FirstOrDefault(), out var ts))
        {
            why = "no signature";
            return false;
        }
        if (!Signing.IsFresh(ts))
        {
            why = "stale timestamp";
            return false;
        }
        using var agentKey = Signing.ImportPem(server.AgentPublicKeyPem!);
        var canonical = Signing.CanonicalResponse((int)response.StatusCode, nonce, ts, server.Id.ToString(), payload);
        if (!Signing.Verify(agentKey, canonical, sigs.First()))
        {
            why = "signature mismatch";
            return false;
        }
        return true;
    }

    private static string? TryError(byte[] payload)
    {
        try
        {
            return JsonSerializer.Deserialize(payload, ProtocolJson.Default.ErrorResult)?.Error;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
