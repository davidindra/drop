using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Drop.Auth;
using Drop.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Drop.Tests;

/// <summary>The application on the TestServer with its own data directory.</summary>
public sealed class TestApp : IAsyncDisposable
{
    public const string AppUrl = "https://drop.test";
    private readonly WebApplication _app;
    private readonly string _data;

    private TestApp(WebApplication app, string data)
    {
        _app = app;
        _data = data;
    }

    public TestServer Server => _app.GetTestServer();
    public IServiceProvider Services => _app.Services;

    public static async Task<TestApp> StartAsync(bool subdomain = true, Dictionary<string, string?>? extra = null)
    {
        var data = Path.Combine(Path.GetTempPath(), "drop-test-" + Guid.NewGuid().ToString("N"));
        var settings = new Dictionary<string, string?>
        {
            ["DROP_APP_URL"] = AppUrl,
            ["DROP_DATA"] = data,
            ["DROP_DEV_AUTH"] = "true",
            ["DROP_MAX_UPLOAD"] = "5MB",
            ["DROP_MAX_UNPACKED"] = "10MB",
            ["DROP_MAX_FILES"] = "50",
        };
        if (subdomain)
        {
            settings["DROP_CONTENT_DOMAIN"] = "content.test";
        }

        foreach (var (k, v) in extra ?? [])
        {
            settings[k] = v;
        }

        var app = DropApp.Build([], b =>
        {
            b.WebHost.UseTestServer();
            b.Configuration.AddInMemoryCollection(settings);
            b.Logging.ClearProviders();
        });
        await app.StartAsync();
        return new TestApp(app, data);
    }

    public HttpClient Client() =>
        new(new CookieHandler(Server.CreateHandler())) { BaseAddress = new Uri(AppUrl) };

    public async Task<(UserRow User, string Token)> UserWithTokenAsync(string name, bool admin = false)
    {
        var user = await Services.GetRequiredService<Store>().UpsertUserAsync("dev", name, name, name, null, admin);
        var (_, plain) = await Services.GetRequiredService<TokenService>().CreateAsync(user.Id, "test", null);
        return (user, plain);
    }

    /// <summary>Sign in with the development form (with the antiforgery token).</summary>
    public static async Task LoginAsync(HttpClient client, string name, bool admin = false)
    {
        var page = await client.GetStringAsync("/login");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        var form = new Dictionary<string, string> { ["name"] = name, ["__RequestVerificationToken"] = token, ["returnUrl"] = "/" };
        if (admin)
        {
            form["admin"] = "true";
        }

        var res = await client.PostAsync("/login", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
    }

    public static async Task<string> CsrfAsync(HttpClient client)
    {
        var page = await client.GetStringAsync("/");
        return Regex.Match(page, "name=\"drop-csrf\" content=\"([^\"]+)\"").Groups[1].Value;
    }

    public static MultipartFormDataContent Multipart(params (string Path, string Content)[] files)
    {
        var m = new MultipartFormDataContent();
        foreach (var (path, content) in files)
        {
            var c = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
            c.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            m.Add(c, "files", path);
        }

        return m;
    }

    public static HttpRequestMessage Request(HttpMethod method, string url, string? token = null, HttpContent? content = null)
    {
        var r = new HttpRequestMessage(method, url) { Content = content };
        if (token is not null)
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return r;
    }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expected, $"Expected {expected}, received {res.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_data, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>The TestServer has no cookie support. This handler keeps the cookies in a CookieContainer (by host, path and Secure).</summary>
public sealed class CookieHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public CookieContainer Cookies { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var header = Cookies.GetCookieHeader(request.RequestUri!);
        if (!string.IsNullOrEmpty(header))
        {
            request.Headers.Remove("Cookie");
            request.Headers.Add("Cookie", header);
        }

        var res = await base.SendAsync(request, ct);
        if (res.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var v in values)
            {
                Cookies.SetCookies(request.RequestUri!, v);
            }
        }

        return res;
    }
}
