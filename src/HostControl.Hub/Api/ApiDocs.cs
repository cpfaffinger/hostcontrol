using HostControl.Hub.Services;

namespace HostControl.Hub.Api;

/// <summary>The API guide (guide.md, embedded) with this hub's URL and the scope table filled in.</summary>
public static class ApiDocs
{
    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(ApiDocs).Assembly.GetManifestResourceStream("HostControl.Hub.Api.guide.md")
                           ?? throw new InvalidOperationException("embedded API guide missing");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static string ScopeTable() => string.Join('\n', ApiScopes.All.Select(s => $"| `{s.Name}` | {s.Role} | {s.Doc} |"));

    public static string Guide(string publicBase) =>
        Template.Value.Replace("{{BASE}}", publicBase, StringComparison.Ordinal).Replace("{{SCOPES}}", ScopeTable(), StringComparison.Ordinal);

    public static string LlmsTxt(string publicBase) => $"""
        # HostControl

        > Central management of Docker workloads (dockerweb stages, docker compose projects) on many servers.
        > Everything the web UI does is available as a REST API with personal access tokens (Authorization: Bearer hct_...).

        - [API guide]({publicBase}/api/v1/guide.md): authentication, scopes, concepts, workflows, errors
        - [OpenAPI description]({publicBase}/api/v1/openapi.json): every operation with parameters, schemas and required scope

        """;
}
