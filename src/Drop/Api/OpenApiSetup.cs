using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Drop.Api;

/// <summary>
/// The OpenAPI document of the REST API (/api/openapi.json) and Swagger UI (/api/swagger).
/// ASP.NET Core makes the document from the endpoints. This class adds the summaries, the upload
/// options and the bearer token, because the upload endpoints read the request body themselves.
/// </summary>
public static class OpenApiSetup
{
    public const string DocumentPath = "/api/openapi.json";
    public const string UiPrefix = "api/swagger";

    private static readonly Dictionary<string, (string Summary, string? Description)> Docs = new()
    {
        ["GET /api/v1/me"] = ("The current user", null),
        ["GET /api/v1/artifacts"] = ("List my artifacts", "Newest first. `q` searches in the titles and in the text of the content (all words must occur), `tag` (more times) gives only artifacts with all these tags. `all=true` lists the artifacts of all users (admins only)."),
        ["POST /api/v1/artifacts"] = ("Upload a new artifact", "Send the files as multipart/form-data (field `files`, more times; the file name is the path), or one .zip/.tar.gz archive as the body. A folder with `index.html`, or one HTML file, becomes a site."),
        ["GET /api/v1/artifacts/{slug}"] = ("Get an artifact with its files and versions", "`views` (the view statistics) is only for persons who can manage the artifact."),
        ["PUT /api/v1/artifacts/{slug}"] = ("Upload a new version", "The same body as the upload of a new artifact. The new files replace all old files; the link stays the same."),
        ["PATCH /api/v1/artifacts/{slug}"] = ("Change the title, the visibility, the expiry or the tags", "Send only the fields to change. `expires`: for example `7d`, or `never`. `tags` replaces all tags (owner only)."),
        ["DELETE /api/v1/artifacts/{slug}"] = ("Delete an artifact", "The link stops working. The maintenance job removes the data later."),
        ["POST /api/v1/artifacts/{slug}/versions/{number}/restore"] = ("Restore an older version", "Makes a new version with the files of the old version."),
        ["PUT /api/v1/put/{filename}"] = ("Upload one file (raw body)", "The body is the file, for example `curl -T report.pdf`. The same query options as the upload of a new artifact."),
        ["POST /api/v1/put/{filename}"] = ("Upload one file (raw body)", "The same as PUT."),
        ["GET /api/v1/artifacts/{slug}/links"] = ("List the share links of an artifact", "A share link opens the artifact also for persons without an account."),
        ["POST /api/v1/artifacts/{slug}/links"] = ("Create a share link", "All fields are optional. `expires`: for example `24h`, `7d` or `never` (default). `password`: the person must type it."),
        ["DELETE /api/v1/artifacts/{slug}/links/{id}"] = ("Revoke a share link", "The link stops working immediately."),
        ["GET /api/v1/tags"] = ("List my tags with their descriptions", "Each user has own tags. Only the owner of an artifact sees its tags."),
        ["POST /api/v1/tags"] = ("Create a tag", null),
        ["PATCH /api/v1/tags/{name}"] = ("Rename a tag or change its description", null),
        ["DELETE /api/v1/tags/{name}"] = ("Delete a tag", "The artifacts stay; only the tag is removed from them."),
        ["GET /api/v1/tokens"] = ("List my API tokens", "Only from the web user interface (sign-in cookie), not with a token."),
        ["POST /api/v1/tokens"] = ("Create an API token", "Only from the web user interface (sign-in cookie), not with a token."),
        ["DELETE /api/v1/tokens/{id}"] = ("Revoke an API token", "Only from the web user interface (sign-in cookie), not with a token."),
    };

    private static readonly (string Name, string Description)[] UploadOptions =
    [
        ("title", "The title. Default: the HTML <title>, the folder name or the file name."),
        ("visibility", "private (default: only you), users (signed-in users) or public."),
        ("tags", "Comma-separated tags; a new name creates a tag."),
        ("expires", "The expiry, for example 24h or 7d. Default: no expiry."),
        ("kind", "site, files or auto (default)."),
        ("entry", "The entry file of a site, if it is not index.html."),
        ("unpack", "1: unpack an uploaded .zip/.tar.gz in a multipart request."),
    ];

    public static IServiceCollection AddDropOpenApi(this IServiceCollection services) =>
        services.AddOpenApi("v1", o =>
        {
            // Only the REST API. The other endpoints (viewer, content, sign-in) are not an API.
            o.ShouldInclude = d => d.RelativePath?.StartsWith("api/v1/", StringComparison.Ordinal) == true;
            o.AddDocumentTransformer((doc, ctx, ct) =>
            {
                doc.Info = new OpenApiInfo
                {
                    Title = "drop API",
                    Version = AppInfo.Version,
                    Description = "Upload and manage files and HTML sites. Send an access token (Access → Access tokens) in the header "
                        + "`Authorization: Bearer <token>`. The source and the README: " + AppInfo.Repository,
                };
                // The default tag is the application name, but the operations have own tags; thus remove the empty group.
                doc.Tags = null;
                doc.Components ??= new OpenApiComponents();
                doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["token"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        Description = "A personal access token from Access → Access tokens.",
                    },
                };
                doc.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("token", doc)] = [] }];
                return Task.CompletedTask;
            });
            o.AddOperationTransformer((op, ctx, ct) =>
            {
                var d = ctx.Description;
                var key = $"{d.HttpMethod} /{d.RelativePath}".Replace("{number:int}", "{number}", StringComparison.Ordinal);
                if (Docs.TryGetValue(key, out var doc))
                {
                    op.Summary = doc.Summary;
                    op.Description = doc.Description;
                }

                op.Tags = new HashSet<OpenApiTagReference> { new(d.RelativePath!.Split('/')[2]) };
                if (key is "POST /api/v1/artifacts" or "PUT /api/v1/artifacts/{slug}" or "PUT /api/v1/put/{filename}" or "POST /api/v1/put/{filename}")
                {
                    AddUpload(op, raw: key.Contains("/put/", StringComparison.Ordinal));
                }

                return Task.CompletedTask;
            });
        });

    /// <summary>The upload endpoints read the body themselves; thus describe the body and the query options here.</summary>
    private static void AddUpload(OpenApiOperation op, bool raw)
    {
        op.Parameters ??= [];
        foreach (var (name, description) in UploadOptions)
        {
            op.Parameters.Add(new OpenApiParameter
            {
                Name = name,
                In = ParameterLocation.Query,
                Description = description,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
        }

        var binary = new OpenApiMediaType { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } };
        var content = new Dictionary<string, OpenApiMediaType> { ["application/octet-stream"] = binary };
        if (!raw)
        {
            content["multipart/form-data"] = new OpenApiMediaType
            {
                Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["files"] = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Array,
                            Items = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" },
                            Description = "The files. The file name is the path in the artifact, for example css/site.css.",
                        },
                    },
                },
            };
            content["application/zip"] = binary;
            content["application/gzip"] = binary;
        }

        op.RequestBody = new OpenApiRequestBody { Required = true, Content = content };
    }
}
