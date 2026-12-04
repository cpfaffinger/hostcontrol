using System.Security.Claims;
using System.Text.Encodings.Web;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Api;

/// <summary>
/// "Authorization: Bearer hct_..." for /api/v1. Only this scheme is accepted there: the session cookie of the web
/// UI never authorizes an API call, so the API needs no CSRF protection.
/// </summary>
public sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiTokenService tokens, IOptions<HubOptions> hub)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiToken";
    public const string ScopeClaim = "hc_scope";
    public const string TokenClaim = "hc_token";
    public const string TokenNameClaim = "hc_token_name";
    private const string CallerKey = "hc_api_caller";
    private const string FailureKey = "hc_api_failure";

    public static ApiCaller? CallerOf(HttpContext ctx) => ctx.Items[CallerKey] as ApiCaller;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.Length == 0) return Fail("missing Authorization header (expected: Bearer hct_...)");
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Fail("Authorization header must be: Bearer <token>");

        var (caller, failure) = await tokens.ValidateAsync(header["Bearer ".Length..].Trim(), Context.Connection.RemoteIpAddress?.ToString(), Context.RequestAborted);
        if (caller is null)
            return Fail(failure switch
            {
                ApiTokenService.Failure.Expired => "token expired",
                ApiTokenService.Failure.Revoked => "token revoked",
                _ => "token unknown",
            });

        Context.Items[CallerKey] = caller;
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, caller.UserId),
            new(ClaimTypes.Name, caller.UserName),
            new(ClaimTypes.Role, caller.Role),
            new(TokenClaim, caller.TokenId.ToString()),
            new(TokenNameClaim, caller.TokenName),
            .. caller.Scopes.Select(s => new Claim(ScopeClaim, s)),
        ];
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName, ClaimTypes.Name, ClaimTypes.Role));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    private AuthenticateResult Fail(string message)
    {
        Context.Items[FailureKey] = message;
        return AuthenticateResult.Fail(message);
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var message = Context.Items[FailureKey] as string ?? "authentication required";
        var docs = hub.Value.PublicBase + HubApi.Prefix;
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        // A quoted-string: keep only characters that cannot end it or the header (the body has the full text).
        var description = new string(message.Where(c => c >= ' ' && c != '"' && c != '\\' && c < 127).ToArray());
        Response.Headers.WWWAuthenticate = $"Bearer realm=\"hostcontrol\", error=\"invalid_token\", error_description=\"{description}\"";
        // RFC 8631: where a client finds the description of this API.
        Response.Headers.Link = $"<{docs}/openapi.json>; rel=\"service-desc\", <{docs}/guide.md>; rel=\"service-doc\"";
        await Response.WriteAsJsonAsync(new ErrorResult($"{message}; API documentation: {docs}/guide.md"), ProtocolJson.Default.ErrorResult);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        await Response.WriteAsJsonAsync(new ErrorResult("forbidden"), ProtocolJson.Default.ErrorResult);
    }
}
