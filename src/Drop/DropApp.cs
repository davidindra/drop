using System.Security.Claims;
using Drop.Api;
using Drop.Auth;
using Drop.Config;
using Drop.Content;
using Drop.Data;
using Drop.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Drop;

public static class DropApp
{
    /// <summary>The rate limit policy for the sign-in form (protection against password guessing).</summary>
    public const string LoginRateLimit = "login";

    /// <summary>Build the application. Tests use <paramref name="configure"/> to add settings or the TestServer.</summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(DropApp).Assembly.GetName().Name,
        });
        configure?.Invoke(builder);

        var options = DropOptions.FromConfiguration(builder.Configuration);
        var services = builder.Services;
        services.AddSingleton(options);
        services.AddHttpContextAccessor();
        services.AddSingleton<Localization.Text>();
        services.AddSingleton<Db>();
        services.AddSingleton<Store>();
        services.AddHttpClient(nameof(Avatars), c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton<BlobStore>();
        services.AddSingleton<UploadReader>();
        services.AddSingleton<ArtifactService>();
        services.AddSingleton<TokenService>();
        services.AddSingleton<ShareLinks>();
        services.AddSingleton<ContentUrls>();
        services.AddSingleton<ContentAuth>();
        services.AddSingleton<ContentFrame>();
        services.AddSingleton<Thumbnails>();
        services.AddSingleton<Maintenance>();
        services.AddHostedService(sp => sp.GetRequiredService<Maintenance>());
        services.AddSingleton<ScheduledBackup>();
        services.AddHostedService(sp => sp.GetRequiredService<ScheduledBackup>());
        services.AddSingleton<ContentHandler>();
        services.AddSingleton<SearchIndex>();
        services.AddSingleton<SiteData>();
        services.AddHostedService(sp => sp.GetRequiredService<SearchIndex>());
        services.AddDropOpenApi();

        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = options.MaxUploadBytes + 1024 * 1024);

        services.Configure<ForwardedHeadersOptions>(f =>
        {
            // The application runs behind a reverse proxy (NPM). The proxy sends the Host header without a change.
            f.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            f.KnownIPNetworks.Clear();
            f.KnownProxies.Clear();
        });

        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDir, "keys")))
            .SetApplicationName("drop");

        services.AddAntiforgery(a =>
        {
            a.HeaderName = DropApi.CsrfHeader;
            a.Cookie.Name = options.AppIsHttps ? "__Host-drop-csrf" : "drop-csrf";
            a.Cookie.SecurePolicy = options.AppIsHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.None;
        });

        services.AddWebEncoders(e => e.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));
        ConfigureAuthentication(services, options);
        services.AddAuthorization();
        services.AddRateLimiter(r =>
        {
            r.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            r.AddPolicy(LoginRateLimit, ctx => HttpMethods.IsPost(ctx.Request.Method)
                ? System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5) })
                : System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("get"));
        });
        services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools([typeof(Api.McpTools)]);
        services.AddRazorPages(o => o.Conventions.AuthorizeFolder("/").AllowAnonymousToPage("/Index").AllowAnonymousToPage("/View").AllowAnonymousToPage("/Login").AllowAnonymousToPage("/Denied").AllowAnonymousToPage("/Share"));

        var app = builder.Build();
        app.Services.GetRequiredService<Db>().Migrate(app.Logger);
        LogStartup(app.Logger, options);

        app.UseForwardedHeaders();
        app.Use(async (ctx, next) =>
        {
            Localization.Text.Detect(ctx);
            await next(ctx);
        });
        app.UseMiddleware<ErrorMiddleware>();

        // The artifact content: a separate branch. The application (cookies, pages, API) does not touch it.
        var urls = app.Services.GetRequiredService<ContentUrls>();
        app.Use(async (ctx, next) =>
        {
            var match = urls.Match(ctx.Request);
            if (match is null)
            {
                await next(ctx);
                return;
            }

            await ctx.RequestServices.GetRequiredService<ContentHandler>().HandleAsync(ctx, match);
        });

        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "same-origin";
            // /auth/grant also runs in the iframe of the viewer (a redirect for private content). It is only a 302.
            if (!ctx.Request.Path.StartsWithSegments("/auth/grant"))
            {
                h.XFrameOptions = "DENY";
                // Swagger UI has inline styles; the page shows only the API description of this server.
                var styles = ctx.Request.Path.StartsWithSegments("/" + OpenApiSetup.UiPrefix) ? "'self' 'unsafe-inline'" : "'self'";
                h.ContentSecurityPolicy = $"default-src 'self'; img-src 'self' data:; style-src {styles}; script-src 'self'; "
                    + $"frame-src {urls.FrameSource()}; frame-ancestors 'none'; form-action 'self' "
                    + (options.Oidc is null ? "" : new Uri(options.Oidc.Issuer).GetLeftPart(UriPartial.Authority));
            }

            await next(ctx);
        });

        app.UseStaticFiles();
        app.UseSwaggerUI(o =>
        {
            o.RoutePrefix = OpenApiSetup.UiPrefix;
            o.SwaggerEndpoint(OpenApiSetup.DocumentPath, "drop API");
            o.DocumentTitle = "drop API";
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.UseAntiforgery();

        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();
        app.MapGet("/highlight.css", () => Results.Text(CodeHighlight.Css, "text/css")).AllowAnonymous();
        app.MapGet(Previews.MermaidUrl, Previews.MermaidScript).AllowAnonymous();
        app.MapGet("/tokens", () => Results.Redirect("/access/tokens")).AllowAnonymous();
        app.MapGet("/cli/drop", (ContentUrls urls) =>
        {
            // The drop command with the address of this server as the default.
            using var stream = typeof(DropApp).Assembly.GetManifestResourceStream("Drop.cli.drop")!;
            var script = new StreamReader(stream).ReadToEnd()
                .Replace("${DROP_SERVER:-https://drop.davidindra.cz}", "${DROP_SERVER:-" + urls.AppOrigin() + "}", StringComparison.Ordinal);
            return Results.Text(script, "text/x-shellscript");
        }).AllowAnonymous();
        app.MapGet("/auth/grant", GrantAsync).RequireAuthorization();
        app.MapGet("/avatar/{id}", async (string id, Store store, HttpContext ctx) =>
        {
            // The URL contains the version (?v=), thus the browser can keep the image for a long time.
            if (await store.GetAvatarAsync(id) is not { } image)
            {
                return Results.NotFound();
            }

            ctx.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(image, "image/webp");
        }).RequireAuthorization();
        app.MapGet("/lang/{code}", (HttpContext ctx, string code, string? r) =>
        {
            // Keep the selected language in a cookie for one year. Return only to a local path.
            if (code is "en" or "cs")
            {
                ctx.Response.Cookies.Append(Localization.Text.CookieName, code, new CookieOptions
                {
                    MaxAge = TimeSpan.FromDays(365), SameSite = SameSiteMode.Lax, Secure = ctx.Request.IsHttps, HttpOnly = true, IsEssential = true,
                });
            }

            var back = string.IsNullOrEmpty(r) || r[0] != '/' || r.StartsWith("//", StringComparison.Ordinal) || r.Contains('\\') ? "/" : r;
            return Results.Redirect(back);
        }).AllowAnonymous();
        app.MapDropApi();
        app.MapOpenApi(OpenApiSetup.DocumentPath).AllowAnonymous();
        app.MapViewerFiles();

        // MCP for agents: only an API token, not the sign-in cookie (a cookie request could come from a different site).
        app.MapMcp("/mcp").RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute { AuthenticationSchemes = Schemes.Token });
        app.MapRazorPages();
        return app;
    }

    /// <summary>The application issues a short-lived grant for the content to a signed-in user with access.</summary>
    private static async Task<IResult> GrantAsync(HttpContext ctx, string? slug, string? r, Store store, ContentAuth auth, Localization.Text t)
    {
        var u = CurrentUser.Require(ctx);
        var a = slug is null ? null : await store.GetArtifactBySlugAsync(slug);
        if (a is null || !a.IsLive(Clock.Now()))
        {
            return Results.Text(t["The artifact does not exist."], statusCode: 404);
        }

        if (!Access.CanView(u, a))
        {
            return Results.Text(t["You do not have access to this artifact."], statusCode: 403);
        }

        return Results.Redirect(auth.GrantRedirect(a.Slug, u.Id, r ?? "/"));
    }

    private static void ConfigureAuthentication(IServiceCollection services, DropOptions options)
    {
        var auth = services.AddAuthentication(o =>
        {
            o.DefaultScheme = Schemes.Smart;
            o.DefaultSignInScheme = Schemes.Cookie;
            o.DefaultSignOutScheme = Schemes.Cookie;
        });

        auth.AddPolicyScheme(Schemes.Smart, null, p => p.ForwardDefaultSelector =
            ctx => TokenService.FromHeader(ctx.Request) is not null ? Schemes.Token : Schemes.Cookie);

        auth.AddScheme<AuthenticationSchemeOptions, TokenAuthHandler>(Schemes.Token, null);

        auth.AddCookie(Schemes.Cookie, c =>
        {
            c.Cookie.Name = options.AppIsHttps ? "__Host-drop" : "drop";
            c.Cookie.HttpOnly = true;
            c.Cookie.SameSite = SameSiteMode.Lax;
            c.Cookie.SecurePolicy = options.AppIsHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.None;
            c.ExpireTimeSpan = TimeSpan.FromDays(7);
            c.SlidingExpiration = true;
            c.LoginPath = "/login";
            c.AccessDeniedPath = "/denied";
            c.Events.OnRedirectToLogin = ctx => ApiOr(ctx, 401, TokenAuthHandler.NeedAuth);
            c.Events.OnRedirectToAccessDenied = ctx => ApiOr(ctx, 403, TokenAuthHandler.NoPermission);
        });

        if (options.Oidc is { } oidc)
        {
            auth.AddOpenIdConnect(Schemes.Oidc, o =>
            {
                o.Authority = oidc.Issuer;
                o.ClientId = oidc.ClientId;
                o.ClientSecret = oidc.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;
                o.UsePkce = true;
                o.CallbackPath = "/auth/callback";
                o.SignInScheme = Schemes.Cookie;
                o.MapInboundClaims = false;
                o.GetClaimsFromUserInfoEndpoint = false;
                o.SaveTokens = false;
                o.Scope.Clear();
                foreach (var s in oidc.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    o.Scope.Add(s);
                }

                o.Events.OnRedirectToIdentityProvider = ctx =>
                {
                    var redirect = options.AppOrigin + "/auth/callback";
                    ctx.ProtocolMessage.RedirectUri = redirect;
                    return Task.CompletedTask;
                };
                o.Events.OnTokenValidated = ctx => OnOidcLoginAsync(ctx, options);
                o.Events.OnRemoteFailure = ctx =>
                {
                    ctx.Response.Redirect("/denied?reason=" + Uri.EscapeDataString(ctx.Failure?.Message ?? "The sign-in failed."));
                    ctx.HandleResponse();
                    return Task.CompletedTask;
                };
            });
        }
    }

    private static async Task OnOidcLoginAsync(TokenValidatedContext ctx, DropOptions options)
    {
        var p = ctx.Principal!;
        var sub = p.FindFirstValue("sub");
        if (string.IsNullOrEmpty(sub))
        {
            ctx.Fail("Poskytovatel identity neposlal sub.");
            return;
        }

        var groups = p.FindAll("groups").Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (options.AllowedGroups.Count > 0 && !options.AllowedGroups.Any(groups.Contains))
        {
            ctx.Fail("You are not a member of a permitted group.");
            return;
        }

        var username = p.FindFirstValue("preferred_username");
        var email = p.FindFirstValue("email");
        var isAdmin = options.AdminGroups.Any(groups.Contains)
            || options.AdminUsers.Any(a => a.Equals(username, StringComparison.OrdinalIgnoreCase) || a.Equals(email, StringComparison.OrdinalIgnoreCase));

        var store = ctx.HttpContext.RequestServices.GetRequiredService<Store>();
        var user = await store.UpsertUserAsync("oidc", sub, username, p.FindFirstValue("name"), email, isAdmin);
        await UpdateAvatarAsync(ctx.HttpContext, store, user, p.FindFirstValue("picture"), new Uri(options.Oidc!.Issuer));
        await store.AuditAsync(user.Id, "login", "oidc");
        ctx.Principal = DropClaims.Principal(user, Schemes.Cookie);
    }

    /// <summary>
    /// Keep a copy of the profile picture from the claim "picture". If the identity provider does not send
    /// the claim, remove the picture. If the download fails, keep the old picture: the sign-in must not fail.
    /// </summary>
    private static async Task UpdateAvatarAsync(HttpContext http, Store store, UserRow user, string? picture, Uri issuer)
    {
        var logger = http.RequestServices.GetRequiredService<ILogger<UserRow>>();
        if (string.IsNullOrWhiteSpace(picture))
        {
            logger.LogInformation("The ID token of the user {User} has no claim \"picture\"; the header shows the initial", user.Id);
            if (user.AvatarAt is not null)
            {
                user.AvatarAt = await store.SetAvatarAsync(user.Id, null);
            }

            return;
        }

        try
        {
            var client = http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(Avatars));
            var (image, problem) = await Avatars.TryLoadAsync(picture, issuer, client, http.RequestAborted);
            if (image is not null)
            {
                user.AvatarAt = await store.SetAvatarAsync(user.Id, image);
                logger.LogInformation("The profile picture of the user {User} is updated", user.Id);
            }
            else
            {
                logger.LogWarning("The profile picture of the user {User} is not usable: {Problem}", user.Id, problem);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(e, "The profile picture of the user {User} is not available", user.Id);
        }
    }

    private static Task ApiOr(RedirectContext<CookieAuthenticationOptions> ctx, int status, string message)
    {
        if (ctx.Request.Path.StartsWithSegments("/api"))
        {
            ctx.Response.StatusCode = status;
            return ctx.Response.WriteAsJsonAsync(new { error = message });
        }

        ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    }

    private static void LogStartup(ILogger logger, DropOptions o)
    {
        logger.LogInformation("drop: application {App}, content {Mode} {Content}, data {Data}",
            o.AppOrigin, o.ContentMode, o.ContentMode == ContentMode.Subdomain ? $"*.{o.ContentDomain}" : o.ContentBaseUrl.ToString(), o.DataDir);
        if (o.DevAuth)
        {
            logger.LogWarning("DROP_DEV_AUTH=true: sign-in without verification (the user selects a name). Use it only for local development.");
        }

        if (o.ContentMode == ContentMode.Path)
        {
            logger.LogInformation("The content uses the Path mode: the artifact HTML runs in a CSP sandbox (without localStorage and cookies). For production, DROP_CONTENT_DOMAIN is recommended.");
            if (!o.ContentSecureContext)
            {
                logger.LogWarning("The content is not on HTTPS or localhost: private artifacts in the sandbox cannot load their subresources (the cookie needs SameSite=None; Secure).");
            }
        }
    }
}

/// <summary>Converts a <see cref="DropException"/> and a body that is too large to a response in the language of the request.</summary>
public sealed class ErrorMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (DropException e) when (!ctx.Response.HasStarted)
        {
            var t = ctx.RequestServices.GetRequiredService<Localization.Text>();
            await WriteAsync(ctx, e.Status, t.Format(e.Template, e.Args));
        }
        catch (BadHttpRequestException e) when (!ctx.Response.HasStarted)
        {
            await WriteAsync(ctx, e.StatusCode, e.StatusCode == 413
                ? ctx.RequestServices.GetRequiredService<Localization.Text>()["The upload is larger than the server permits."]
                : "Bad request: " + e.Message);
        }
    }

    private static async Task WriteAsync(HttpContext ctx, int status, string message)
    {
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Headers.Accept.ToString().Contains("json", StringComparison.Ordinal))
        {
            await ctx.Response.WriteAsJsonAsync(new { error = message });
        }
        else
        {
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync(message + "\n");
        }
    }
}
