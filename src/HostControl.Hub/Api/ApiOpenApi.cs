using HostControl.Hub.Services;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace HostControl.Hub.Api;

/// <summary>Shapes the generated OpenAPI document of /api/v1 so that people and AI agents can work from it alone.</summary>
public static class ApiOpenApi
{
    public const string DocumentName = "v1";
    private const string SchemeName = "token";

    public static void Configure(OpenApiOptions o, HubOptions hub)
    {
        o.ShouldInclude = d => d.RelativePath?.StartsWith("api/v1/", StringComparison.Ordinal) == true;

        o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info = new OpenApiInfo
            {
                Title = "HostControl API",
                Version = "1",
                Description = ApiDocs.Guide(hub.PublicBase),
            };
            doc.Servers = [new OpenApiServer { Url = hub.PublicBase, Description = "this hub" }];
            doc.Components ??= new OpenApiComponents();
            doc.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            doc.Components.SecuritySchemes[SchemeName] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "hct_<43 characters>",
                Description = "Personal access token, created in the web UI under API. Its permissions are its scopes limited by the owner's role.",
            };
            doc.Tags = new HashSet<OpenApiTag>
            {
                new() { Name = "Token", Description = "The calling token." },
                new() { Name = "Servers", Description = "Hosts with a HostControl agent: add, check, update, remove." },
                new() { Name = "Units", Description = "Dockerweb stages and compose projects: state, details, logs, start/stop/restart." },
                new() { Name = "Backups", Description = "Backup slots 0-9 of dockerweb stages." },
                new() { Name = "Images", Description = "Image versions of dockerweb stages and compose projects, their updates and the history." },
                new() { Name = "Jobs", Description = "Progress and result of actions." },
                new() { Name = "Audit", Description = "Log of all changes." },
                new() { Name = "Users", Description = "Users and roles (admin)." },
            };
            return Task.CompletedTask;
        });

        o.AddOperationTransformer((op, ctx, _) =>
        {
            var scope = ctx.Description.ActionDescriptor.EndpointMetadata.OfType<RequiredScope>().LastOrDefault();
            var needs = scope is null
                ? "Required scope: none (any valid token)."
                : $"Required scope: `{scope.Scope}` (lowest role: {ApiScopes.Find(scope.Scope)?.Role})." +
                  (scope.Unrestricted ? " Not available to tokens limited to servers." : "") +
                  (scope.Production ? $" On production units also `{ApiScopes.ProductionControl}`." : "");
            op.Description = string.IsNullOrEmpty(op.Description) ? needs : op.Description + "\n\n" + needs;

            // Machine-readable as well: clients can pick operations by the scopes they hold.
            if (scope is not null)
            {
                op.Extensions ??= new Dictionary<string, IOpenApiExtension>();
                op.Extensions["x-required-scope"] = new JsonNodeExtension(System.Text.Json.Nodes.JsonValue.Create(scope.Scope));
                if (ApiScopes.Find(scope.Scope) is { } known)
                    op.Extensions["x-minimum-role"] = new JsonNodeExtension(System.Text.Json.Nodes.JsonValue.Create(known.Role));
                op.Extensions["x-all-servers-only"] = new JsonNodeExtension(System.Text.Json.Nodes.JsonValue.Create(scope.Unrestricted));
                if (scope.Production)
                    op.Extensions["x-production-scope"] = new JsonNodeExtension(System.Text.Json.Nodes.JsonValue.Create(ApiScopes.ProductionControl));
            }

            op.Security ??= [];
            op.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(SchemeName, ctx.Document)] = scope is null ? [] : [scope.Scope],
            });
            op.Responses ??= new OpenApiResponses();
            // Input that cannot be read is refused before the endpoint runs, so the endpoints do not list it themselves.
            var body = op.RequestBody is not null;
            if (body || op.Parameters?.Any(p => p.In == ParameterLocation.Query && p.Schema?.Type is { } type && !type.HasFlag(JsonSchemaType.String)) == true)
                op.Responses.TryAdd("400", new OpenApiResponse { Description = "Invalid input; the message names the field or parameter." });
            if (body) op.Responses.TryAdd("415", new OpenApiResponse { Description = "The body is not sent as Content-Type: application/json." });
            op.Responses.TryAdd("401", new OpenApiResponse { Description = "Token missing, unknown, expired or revoked." });
            if (scope is not null)
                op.Responses.TryAdd("403", new OpenApiResponse { Description = $"The token lacks scope {scope.Scope}, or the action is not allowed." });
            op.Responses.TryAdd("429", new OpenApiResponse { Description = "Rate limit exceeded; retry later." });
            return Task.CompletedTask;
        });
    }
}
