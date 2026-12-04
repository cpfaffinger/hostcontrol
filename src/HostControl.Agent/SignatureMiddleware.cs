using System.Collections.Concurrent;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>Remembers nonces of accepted requests for twice the allowed clock skew, so a request cannot be replayed.</summary>
public sealed class NonceCache
{
    private readonly ConcurrentDictionary<string, long> _seen = new();
    private long _lastPurge;

    /// <summary>
    /// The cache starts empty with every process. Requests signed before this moment may have been seen by the
    /// previous process, so they are refused: a request recorded shortly before a restart (every update restarts
    /// the agent) could otherwise be sent again while its timestamp is still fresh. Timestamps have whole seconds,
    /// so the start second itself counts as "before": <see cref="StartSecondGate"/> keeps the agent from taking
    /// requests until that second is over, so no request signed after the start is refused.
    /// </summary>
    public long StartedAt { get; init; } = Signing.Now();

    public bool IsBeforeStart(long timestamp) => timestamp <= StartedAt;

    public bool TryAdd(string nonce)
    {
        var now = Signing.Now();
        if (now - Interlocked.Read(ref _lastPurge) > 30)
        {
            Interlocked.Exchange(ref _lastPurge, now);
            var limit = now - 2 * (long)Signing.MaxSkew.TotalSeconds;
            foreach (var (key, at) in _seen)
                if (at < limit) _seen.TryRemove(key, out _);
        }
        return _seen.TryAdd(nonce, now);
    }
}

/// <summary>Holds back the server start until the second in which the nonce cache started is over.</summary>
public sealed class StartSecondGate(NonceCache nonces) : IHostedService
{
    private readonly TaskCompletionSource _passed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the start second is over.</summary>
    public Task Passed => _passed.Task;

    public async Task StartAsync(CancellationToken ct)
    {
        while (Signing.Now() <= nonces.StartedAt)
            await Task.Delay(50, ct);
        _passed.TrySetResult();
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Verifies the hub's signature on every /v1 request and signs every /v1 response with the agent key.
/// Requests without a valid, fresh, unused signature addressed to this server never reach an endpoint.
/// </summary>
public sealed class SignatureMiddleware(RequestDelegate next, AgentState state, NonceCache nonces, ILogger<SignatureMiddleware> log)
{
    private const int MaxBodyBytes = 1024 * 1024;

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!ctx.Request.Path.StartsWithSegments("/v1"))
        {
            await next(ctx);
            return;
        }

        var h = ctx.Request.Headers;
        string keyId = h[Signing.HeaderKeyId].ToString(), nonce = h[Signing.HeaderNonce].ToString(), sig = h[Signing.HeaderSignature].ToString();
        if (keyId.Length == 0 || nonce.Length is < 16 or > 64 || sig.Length == 0 || !long.TryParse(h[Signing.HeaderTimestamp], out var ts))
        {
            await Reject(ctx, "missing or malformed signature headers");
            return;
        }
        if (!Signing.IsFresh(ts))
        {
            await Reject(ctx, "timestamp outside the allowed window (check the clocks)");
            return;
        }
        var hubKey = state.HubKeys.FirstOrDefault(k => k.Id == keyId).Key;
        if (hubKey is null)
        {
            await Reject(ctx, "unknown hub key");
            return;
        }

        byte[] body;
        if (ctx.Request.ContentLength is > MaxBodyBytes)
        {
            await Reject(ctx, "request body too large", StatusCodes.Status413PayloadTooLarge);
            return;
        }
        using (var ms = new MemoryStream())
        {
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            body = ms.ToArray();
        }
        if (body.Length > MaxBodyBytes)
        {
            await Reject(ctx, "request body too large", StatusCodes.Status413PayloadTooLarge);
            return;
        }

        var pathAndQuery = ctx.Request.Path.ToUriComponent() + ctx.Request.QueryString.ToUriComponent();
        var canonical = Signing.CanonicalRequest(ctx.Request.Method, pathAndQuery, ts, nonce, state.Config.ServerId, body);
        if (!Signing.Verify(hubKey, canonical, sig))
        {
            await Reject(ctx, "invalid signature");
            return;
        }
        if (nonces.IsBeforeStart(ts))
        {
            await Reject(ctx, "request was signed before the agent started");
            return;
        }
        if (!nonces.TryAdd(nonce))
        {
            await Reject(ctx, "nonce already used");
            return;
        }

        ctx.Request.Body = new MemoryStream(body);

        var original = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try
        {
            await next(ctx);
        }
        catch (Exception ex) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            // Without this the hub would get an unsigned, empty 500 from Kestrel and could only show "HTTP 500".
            log.LogError(ex, "{Method} {Path} failed", ctx.Request.Method, ctx.Request.Path);
            ctx.Response.Clear();
            buffer.SetLength(0);
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var message = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            buffer.Write(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ErrorResult(message), ProtocolJson.Default.ErrorResult));
        }
        finally
        {
            ctx.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        var rts = Signing.Now();
        var rsig = Signing.Sign(state.AgentKey, Signing.CanonicalResponse(ctx.Response.StatusCode, nonce, rts, state.Config.ServerId, bytes));
        ctx.Response.Headers[Signing.HeaderKeyId] = state.AgentKeyId;
        ctx.Response.Headers[Signing.HeaderTimestamp] = rts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ctx.Response.Headers[Signing.HeaderSignature] = rsig;
        ctx.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes, ctx.RequestAborted);
    }

    private async Task Reject(HttpContext ctx, string reason, int status = StatusCodes.Status401Unauthorized)
    {
        log.LogWarning("rejected {Method} {Path} from {Ip}: {Reason}", ctx.Request.Method, ctx.Request.Path, ctx.Connection.RemoteIpAddress, reason);
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new ErrorResult(reason), ProtocolJson.Default.ErrorResult);
    }
}
