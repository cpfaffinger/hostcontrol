using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Hub.Api;

/// <summary>What a caller gets when a request fails: a page for people, JSON with the reason for the API.</summary>
public static partial class HubErrors
{
    /// <summary>First in the pipeline, so that nothing that fails later is needed for the answer.</summary>
    public static void Use(WebApplication app)
    {
        // A fixed page, not a Razor page: that would run through sign-in again, which needs the database - and a
        // database that does not answer is the most likely reason for being here.
        if (!app.Environment.IsDevelopment()) app.UseExceptionHandler(e => e.Run(WritePageAsync));
        app.UseWhen(c => c.Request.Path.StartsWithSegments(HubApi.Prefix), api =>
        {
            api.UseExceptionHandler(e => e.Run(ctx => WriteAsync(ctx, StatusCodes.Status500InternalServerError, "internal error in the hub")));
            api.Use(DescribeAsync);
        });
    }

    private static async Task WritePageAsync(HttpContext ctx)
    {
        // The same number as in the log entry of the exception.
        var id = HtmlEncoder.Default.Encode(Activity.Current?.Id ?? ctx.TraceIdentifier);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        // The exception handler has removed the headers of all other answers.
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; frame-ancestors 'none'; base-uri 'none'";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        await ctx.Response.WriteAsync($"""
            <!DOCTYPE html>
            <html lang="de">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1" />
                <title>Fehler · HostControl</title>
                <link rel="stylesheet" href="/css/site.css" />
            </head>
            <body>
            <main class="page">
                <section class="card pad">
                    <h1>Da ist etwas schiefgegangen</h1>
                    <p class="muted mt-xs">Anfrage <code>{id}</code>. Details stehen im Log des Hubs.</p>
                    <p class="mt-l"><a href="/">Zur Übersicht</a></p>
                </section>
            </main>
            </body>
            </html>
            """);
    }

    private static Task WriteAsync(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new ErrorResult(message), ProtocolJson.Default.ErrorResult);
    }

    /// <summary>
    /// Gives the errors a body that ASP.NET answers without one: paths and methods that do not exist, and input it
    /// could not read (see RouteHandlerOptions.ThrowOnBadRequest in <see cref="HubApi.AddHubApi"/>).
    /// </summary>
    private static async Task DescribeAsync(HttpContext ctx, RequestDelegate next)
    {
        try
        {
            await next(ctx);
        }
        catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
        {
            await WriteAsync(ctx, ex.StatusCode, Explain(ex));
            return;
        }
        if (ctx.Response.HasStarted || ctx.Response.StatusCode < 400 || ctx.Response.ContentType is not null || ctx.Response.ContentLength > 0) return;
        await WriteAsync(ctx, ctx.Response.StatusCode, ctx.Response.StatusCode switch
        {
            StatusCodes.Status404NotFound => $"{ctx.Request.Path} does not exist; all paths are in {HubApi.Prefix}/openapi.json",
            StatusCodes.Status405MethodNotAllowed => $"{ctx.Request.Method} is not possible for {ctx.Request.Path}, only {ctx.Response.Headers.Allow}",
            StatusCodes.Status415UnsupportedMediaType => "the body must be JSON (Content-Type: application/json)",
            var status => $"HTTP {status}",
        });
    }

    [GeneratedRegex("^Failed to bind parameter \"(?:.* )?(\\w+)\" from \"(.*)\"\\.$", RegexOptions.Singleline)]
    private static partial Regex Parameter();

    [GeneratedRegex("^The JSON property '(.*?)' could not be mapped", RegexOptions.Singleline)]
    private static partial Regex UnknownField();

    [GeneratedRegex("missing required properties including: (.*?)\\.?$", RegexOptions.Singleline)]
    private static partial Regex MissingFields();

    /// <summary>Says which part of the request is wrong, without the .NET type names of the framework's own texts.</summary>
    private static string Explain(BadHttpRequestException ex)
    {
        if (ex.StatusCode == StatusCodes.Status415UnsupportedMediaType) return "the body must be JSON (Content-Type: application/json)";
        if (ex.InnerException is JsonException json)
        {
            if (UnknownField().Match(json.Message) is { Success: true } unknown) return $"unknown field '{unknown.Groups[1].Value}' in the body";
            if (MissingFields().Match(json.Message) is { Success: true } missing) return $"missing in the body: {missing.Groups[1].Value}";
            // Broken JSON has the reader's own exception inside, a value of the wrong type has another one or none.
            return json.InnerException is not JsonException && json.Path is { Length: > 2 } path ? $"wrong type of value in the body at {path[2..]}" : "the body is not valid JSON";
        }
        if (Parameter().Match(ex.Message) is { Success: true } p) return $"invalid value for {p.Groups[1].Value}: '{p.Groups[2].Value}'";
        return ex.Message.Contains("no body was provided", StringComparison.Ordinal) ? "the request needs a JSON body" : "invalid request";
    }

    /// <summary>
    /// What clients send. A misspelled field must be an error, not "left out": {"produktion": true} would otherwise
    /// take the production mark away. Only for these types - answers may get new fields at any time.
    /// </summary>
    private static readonly HashSet<Type> RequestTypes =
    [
        typeof(ApiAddServerRequest), typeof(ApiProductionRequest), typeof(ApiAgentUrlRequest), typeof(ApiUnitMonitorRequest), typeof(ApiInviteRequest),
        typeof(ApiRoleRequest), typeof(ActionRequest), typeof(MonitorSettings), typeof(MonitorCheck),
    ];

    internal static void StrictRequests(JsonTypeInfo type)
    {
        if (!RequestTypes.Contains(type.Type)) return;
        type.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        // The record has a default (for the agent, which starts without settings); a request without it would switch the monitor off.
        if (type.Type == typeof(MonitorSettings)) type.Properties.Single(p => p.Name == "enabled").IsRequired = true;
    }
}
