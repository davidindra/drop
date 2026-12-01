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
    /// <summary>Sestaví aplikaci. <paramref name="configure"/> umožní testům přidat nastavení nebo TestServer.</summary>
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
        services.AddSingleton<Db>();
        services.AddSingleton<Store>();
        services.AddSingleton<BlobStore>();
        services.AddSingleton<UploadReader>();
        services.AddSingleton<ArtifactService>();
        services.AddSingleton<TokenService>();
        services.AddSingleton<ContentUrls>();
        services.AddSingleton<ContentAuth>();
        services.AddSingleton<ContentFrame>();
        services.AddSingleton<ContentHandler>();

        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = options.MaxUploadBytes + 1024 * 1024);

        services.Configure<ForwardedHeadersOptions>(f =>
        {
            // Běží za reverzní proxy (NPM); hlavičku Host proxy předává beze změny.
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
        services.AddRazorPages(o => o.Conventions.AuthorizeFolder("/").AllowAnonymousToPage("/Index").AllowAnonymousToPage("/View").AllowAnonymousToPage("/Login").AllowAnonymousToPage("/Denied"));

        var app = builder.Build();
        app.Services.GetRequiredService<Db>().Migrate(app.Logger);
        LogStartup(app.Logger, options);

        app.UseForwardedHeaders();
        app.UseMiddleware<ErrorMiddleware>();

        // Obsah artefaktů: vlastní větev, aplikace (cookies, stránky, API) se jí vůbec nedotkne.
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
            // /auth/grant běží i uvnitř iframu prohlížeče (přesměrování soukromého obsahu), je to jen 302.
            if (!ctx.Request.Path.StartsWithSegments("/auth/grant"))
            {
                h.XFrameOptions = "DENY";
                h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; "
                    + $"frame-src {urls.FrameSource()}; frame-ancestors 'none'; form-action 'self' "
                    + (options.Oidc is null ? "" : new Uri(options.Oidc.Issuer).GetLeftPart(UriPartial.Authority));
            }

            await next(ctx);
        });

        app.UseStaticFiles();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapGet("/healthz", () => Results.Text("ok")).AllowAnonymous();
        app.MapGet("/auth/grant", GrantAsync).RequireAuthorization();
        app.MapDropApi();
        app.MapViewerFiles();
        app.MapRazorPages();
        return app;
    }

    /// <summary>Aplikace vydá obsahu krátkodobý grant pro přihlášeného uživatele s přístupem.</summary>
    private static async Task<IResult> GrantAsync(HttpContext ctx, string? slug, string? r, Store store, ContentAuth auth)
    {
        var u = CurrentUser.Require(ctx);
        var a = slug is null ? null : await store.GetArtifactBySlugAsync(slug);
        if (a is null || !a.IsLive(Clock.Now()))
        {
            return Results.Text("Artefakt neexistuje.", statusCode: 404);
        }

        if (!Access.CanView(u, a))
        {
            return Results.Text("K tomuto artefaktu nemáš přístup.", statusCode: 403);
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
            c.Events.OnRedirectToLogin = ctx => ApiOr(ctx, 401, "Je potřeba přihlášení nebo API token (Authorization: Bearer drop_…).");
            c.Events.OnRedirectToAccessDenied = ctx => ApiOr(ctx, 403, "Nemáš oprávnění.");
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
                    ctx.Response.Redirect("/denied?reason=" + Uri.EscapeDataString(ctx.Failure?.Message ?? "Přihlášení selhalo."));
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
            ctx.Fail("Nejsi členem žádné povolené skupiny.");
            return;
        }

        var username = p.FindFirstValue("preferred_username");
        var email = p.FindFirstValue("email");
        var isAdmin = options.AdminGroups.Any(groups.Contains)
            || options.AdminUsers.Any(a => a.Equals(username, StringComparison.OrdinalIgnoreCase) || a.Equals(email, StringComparison.OrdinalIgnoreCase));

        var store = ctx.HttpContext.RequestServices.GetRequiredService<Store>();
        var user = await store.UpsertUserAsync("oidc", sub, username, p.FindFirstValue("name"), email, isAdmin);
        await store.AuditAsync(user.Id, "login", "oidc");
        ctx.Principal = DropClaims.Principal(user, Schemes.Cookie);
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
        logger.LogInformation("drop: aplikace {App}, obsah {Mode} {Content}, data {Data}",
            o.AppOrigin, o.ContentMode, o.ContentMode == ContentMode.Subdomain ? $"*.{o.ContentDomain}" : o.ContentBaseUrl.ToString(), o.DataDir);
        if (o.DevAuth)
        {
            logger.LogWarning("DROP_DEV_AUTH=true: přihlášení bez ověření (výběr uživatele). Jen pro lokální vývoj!");
        }

        if (o.ContentMode == ContentMode.Path)
        {
            logger.LogInformation("Obsah v režimu cest: HTML artefaktů běží v CSP sandboxu (bez localStorage a cookies). Pro produkci doporučeno DROP_CONTENT_DOMAIN.");
            if (!o.ContentSecureContext)
            {
                logger.LogWarning("Obsah není na HTTPS ani localhost: soukromé artefakty se sandboxem nenačtou podsoubory (cookie potřebuje SameSite=None; Secure).");
            }
        }
    }
}

/// <summary>Převede <see cref="DropException"/> a překročení limitu těla na odpověď.</summary>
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
            await WriteAsync(ctx, e.Status, e.Message);
        }
        catch (BadHttpRequestException e) when (!ctx.Response.HasStarted)
        {
            await WriteAsync(ctx, e.StatusCode, e.StatusCode == 413 ? "Nahrávka je větší, než server dovoluje." : "Neplatný požadavek: " + e.Message);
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
