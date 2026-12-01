using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Drop.Config;
using Microsoft.Extensions.Configuration;

namespace Drop.Tests;

public sealed class DropTests
{
    private static readonly (string, string)[] Site =
    [
        ("dist/index.html", "<!doctype html><title>Můj &amp; web</title><link rel=stylesheet href=style.css><h1>Ahoj</h1>"),
        ("dist/style.css", "h1{color:red}"),
        ("dist/img/dot.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>"),
    ];

    [Fact]
    public async Task Api_requires_authentication()
    {
        await using var app = await TestApp.StartAsync();
        var c = app.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/me", "drop_neplatny"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Site_upload_private_by_default_and_grant_flow_on_subdomain()
    {
        await using var app = await TestApp.StartAsync();
        var (_, token) = await app.UserWithTokenAsync("alice");
        var c = app.Client();

        var created = await TestApp.JsonAsync(
            await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", token, TestApp.Multipart(Site))), HttpStatusCode.Created);
        var slug = created.GetProperty("id").GetString()!;
        Assert.Equal("site", created.GetProperty("kind").GetString());
        Assert.Equal("users", created.GetProperty("visibility").GetString());
        Assert.Equal("Můj & web", created.GetProperty("title").GetString());
        Assert.Equal($"https://{slug}.content.test/", created.GetProperty("contentUrl").GetString());

        // Anonym → přesměrování na grant v aplikaci.
        var anon = await c.GetAsync($"https://{slug}.content.test/style.css");
        Assert.Equal(HttpStatusCode.Redirect, anon.StatusCode);
        Assert.Equal($"{TestApp.AppUrl}/auth/grant?slug={slug}&r=%2Fstyle.css", anon.Headers.Location!.ToString());

        // API token jde použít i přímo na obsah.
        var css = await c.SendAsync(TestApp.Request(HttpMethod.Get, $"https://{slug}.content.test/style.css", token));
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css; charset=utf-8", css.Content.Headers.ContentType!.ToString());
        Assert.Equal("nosniff", css.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.DoesNotContain("sandbox", css.Headers.GetValues("Content-Security-Policy").Single()); // jen frame-ancestors

        // Prohlížeč: přihlášení → grant → cookie na subdoméně → obsah.
        var bob = app.Client();
        await TestApp.LoginAsync(bob, "bob");
        var grant = await bob.GetAsync($"/auth/grant?slug={slug}&r=%2F");
        Assert.Equal(HttpStatusCode.Redirect, grant.StatusCode);
        var consume = await bob.GetAsync(grant.Headers.Location);
        Assert.Equal(HttpStatusCode.Redirect, consume.StatusCode);
        Assert.Equal($"https://{slug}.content.test/", consume.Headers.Location!.ToString());
        var setCookie = consume.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith("__Host-drop-v=", setCookie);
        Assert.Contains("samesite=none", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("partitioned", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);

        var page = await bob.GetAsync($"https://{slug}.content.test/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<h1>Ahoj</h1>", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"https://{slug}.content.test/img/dot.svg")).StatusCode);

        // Podvržený grant pro jiný artefakt neprojde.
        var forged = await bob.GetAsync($"https://abcdefghij.content.test/__drop/auth?t=x&r=/");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
    }

    [Fact]
    public async Task Viewer_wraps_content_and_direct_navigation_redirects()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(Site))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        Assert.Equal($"{TestApp.AppUrl}/v/{slug}", a.GetProperty("url").GetString());
        var content = a.GetProperty("contentUrl").GetString()!;

        // prohlížeč s iframem, veřejný jde i bez přihlášení
        var view = await c.GetAsync($"/v/{slug}");
        Assert.Equal(HttpStatusCode.OK, view.StatusCode);
        var html = await view.Content.ReadAsStringAsync();
        Assert.Contains($"<iframe class=\"vframe\" src=\"{content}\"", html);
        Assert.DoesNotContain("allow-top-navigation", html);
        Assert.Contains("frame-src 'self' https://*.content.test", view.Headers.GetValues("Content-Security-Policy").Single());

        // přímé otevření obsahu v prohlížeči → prohlížeč, i s cestou uvnitř artefaktu
        HttpRequestMessage Nav(string url, string dest)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, url);
            r.Headers.Add("Sec-Fetch-Dest", dest);
            r.Headers.Add("Sec-Fetch-Mode", dest == "document" ? "navigate" : "no-cors");
            return r;
        }

        var top = await c.SendAsync(Nav(content, "document"));
        Assert.Equal(HttpStatusCode.Redirect, top.StatusCode);
        Assert.Equal($"{TestApp.AppUrl}/v/{slug}", top.Headers.Location!.OriginalString);
        var deep = await c.SendAsync(Nav(content + "img/dot.svg?x=1", "document"));
        Assert.Equal($"{TestApp.AppUrl}/v/{slug}?p=%2Fimg%2Fdot.svg%3Fx%3D1", deep.Headers.Location!.OriginalString);
        var deepView = await (await c.GetAsync(deep.Headers.Location)).Content.ReadAsStringAsync();
        Assert.Contains($"src=\"{content}img/dot.svg?x=1\"", deepView);

        // v iframu, podzdroje a curl beze změny
        var inFrame = await c.SendAsync(Nav(content, "iframe"));
        Assert.Equal(HttpStatusCode.OK, inFrame.StatusCode);
        Assert.Equal($"frame-ancestors {TestApp.AppUrl}", inFrame.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Nav(content + "style.css", "style"))).StatusCode);

        // stažení: bez přesměrování, jako příloha
        var dl = await c.SendAsync(Nav(content + "style.css?download=1", "document"));
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("attachment", dl.Content.Headers.ContentDisposition!.DispositionType);

        // sandbox jen u aktivního obsahu: web ano, CSS/obrázek ne
        Assert.Contains("sandbox=\"allow-scripts", html);
        Assert.DoesNotContain("sandbox=", await (await c.GetAsync($"/v/{slug}?p=%2Fstyle.css")).Content.ReadAsStringAsync());

        // vnitřní cesta nesmí utéct z artefaktu
        var evil = await (await c.GetAsync($"/v/{slug}?p=%2F%2Fevil.example")).Content.ReadAsStringAsync();
        Assert.Contains($"src=\"{content}\"", evil);
    }

    [Fact]
    public async Task Viewer_files_mode_gallery_text_and_safe_file_endpoint()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public&title=Mix", t,
            TestApp.Multipart(("foto1.png", "png1"), ("foto2.jpg", "jpg2"), ("poznamky.txt", "<b>ahoj</b>"), ("song.mp3", "mp3"),
                ("zprava.pdf", "%PDF"), ("data.bin", "bin"), ("strana.html", "<script>alert(1)</script>")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        Assert.Equal("files", a.GetProperty("kind").GetString());

        var html = await c.GetStringAsync($"/v/{slug}");
        Assert.DoesNotContain("<iframe", html);
        Assert.Contains("class=\"gallery\"", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "data-lightbox").Count);
        Assert.Contains("&lt;b&gt;ahoj&lt;/b&gt;", html);          // text escapovaný
        Assert.Contains("<audio", html);
        Assert.Contains($"/v/{slug}?p=%2Fzprava.pdf", html);       // PDF → samostatně v prohlížeči
        Assert.Contains($"/v/{slug}/zip", html);

        // obrázek inline se sandboxem, HTML/bin jen jako příloha
        var img = await c.GetAsync($"/v/{slug}/f/foto1.png");
        Assert.Equal(HttpStatusCode.OK, img.StatusCode);
        Assert.Null(img.Content.Headers.ContentDisposition);
        Assert.Contains("sandbox", img.Headers.GetValues("Content-Security-Policy").Single());
        var page = await c.GetAsync($"/v/{slug}/f/strana.html");
        Assert.Equal("attachment", page.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("sandbox", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("attachment", (await c.GetAsync($"/v/{slug}/f/foto1.png?download=true")).Content.Headers.ContentDisposition!.DispositionType);

        // zip se všemi soubory
        var zipRes = await c.GetAsync($"/v/{slug}/zip");
        Assert.Equal("application/zip", zipRes.Content.Headers.ContentType!.MediaType);
        using var zip = new ZipArchive(await zipRes.Content.ReadAsStreamAsync());
        Assert.Equal(7, zip.Entries.Count);

        // soukromý: bez přihlášení nic
        var p = TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", t, JsonContent.Create(new { visibility = "private" }));
        await TestApp.JsonAsync(await c.SendAsync(p), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/v/{slug}/f/foto1.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/v/{slug}/zip")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/v/{slug}/f/foto1.png", t))).StatusCode);
    }

    [Fact]
    public async Task Viewer_requires_login_for_private()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var slug = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=private", t,
            TestApp.Multipart(("a.txt", "a")))), HttpStatusCode.Created)).GetProperty("id").GetString();
        var anon = await c.GetAsync($"/v/{slug}");
        Assert.Equal(HttpStatusCode.Redirect, anon.StatusCode);
        Assert.StartsWith("/login", anon.Headers.Location!.PathAndQuery);

        var bob = app.Client();
        await TestApp.LoginAsync(bob, "bob");
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/v/{slug}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/v/neexistuje")).StatusCode);
    }

    [Fact]
    public async Task Visibility_private_users_public()
    {
        await using var app = await TestApp.StartAsync();
        var (_, alice) = await app.UserWithTokenAsync("alice");
        var (_, bob) = await app.UserWithTokenAsync("bob");
        var (_, admin) = await app.UserWithTokenAsync("root", admin: true);
        var c = app.Client();

        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=private", alice,
            TestApp.Multipart(("tajne.txt", "psst")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        var file = $"https://{slug}.content.test/tajne.txt";

        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, bob))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, alice))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, admin))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}", bob))).StatusCode);

        // bob nesmí měnit cizí artefakt
        var patchBob = TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", bob, JsonContent.Create(new { visibility = "public" }));
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(patchBob)).StatusCode);

        var toUsers = TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", alice, JsonContent.Create(new { visibility = "users" }));
        await TestApp.JsonAsync(await c.SendAsync(toUsers), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, bob))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await c.GetAsync(file)).StatusCode);

        var toPublic = TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", alice, JsonContent.Create(new { visibility = "public" }));
        await TestApp.JsonAsync(await c.SendAsync(toPublic), HttpStatusCode.OK);
        var pub = await c.GetAsync(file);
        Assert.Equal(HttpStatusCode.OK, pub.StatusCode);
        Assert.Equal("psst", await pub.Content.ReadAsStringAsync());

        // smazání
        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(TestApp.Request(HttpMethod.Delete, $"/api/v1/artifacts/{slug}", alice))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync(file)).StatusCode);
    }

    [Fact]
    public async Task New_version_keeps_url()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "v1")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        var url = a.GetProperty("contentUrl").GetString()!;
        Assert.Equal("v1", await (await c.GetAsync(url)).Content.ReadAsStringAsync());

        var v2 = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, $"/api/v1/artifacts/{slug}", t,
            TestApp.Multipart(("index.html", "v2"), ("extra.txt", "x")))), HttpStatusCode.OK);
        Assert.Equal(2, v2.GetProperty("version").GetInt32());
        Assert.Equal(url, v2.GetProperty("contentUrl").GetString());
        Assert.Equal("public", v2.GetProperty("visibility").GetString());
        Assert.Equal("v2", await (await c.GetAsync(url)).Content.ReadAsStringAsync());

        var detail = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}", t)), HttpStatusCode.OK);
        Assert.Equal(2, detail.GetProperty("versions").GetArrayLength());
        Assert.Equal(2, detail.GetProperty("files").GetArrayLength());
    }

    [Fact]
    public async Task Quick_put_single_file_with_range()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var body = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4 0123456789"));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, "/api/v1/put/zprava%20Q4.pdf?visibility=public", t, body)), HttpStatusCode.Created);
        Assert.Equal("files", a.GetProperty("kind").GetString());
        Assert.Equal("zprava Q4.pdf", a.GetProperty("title").GetString());
        var fileUrl = a.GetProperty("fileUrl").GetString()!;
        Assert.EndsWith("/zprava%20Q4.pdf", fileUrl);

        // PDF v prohlížeči bez sandboxu (Chrome by ho v sandboxovaném iframu zablokoval)
        var pdfView = await (await c.GetAsync(a.GetProperty("url").GetString())).Content.ReadAsStringAsync();
        Assert.Contains("<iframe", pdfView);
        Assert.DoesNotContain("sandbox=", pdfView);

        var root = await c.GetAsync(a.GetProperty("contentUrl").GetString());
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal(fileUrl, root.Headers.Location!.OriginalString);

        var req = new HttpRequestMessage(HttpMethod.Get, fileUrl);
        req.Headers.Range = new RangeHeaderValue(0, 7);
        var part = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("application/pdf", part.Content.Headers.ContentType!.MediaType);
        Assert.Equal("%PDF-1.4", await part.Content.ReadAsStringAsync());

        var etag = (await c.GetAsync(fileUrl)).Headers.ETag!;
        var cond = new HttpRequestMessage(HttpMethod.Get, fileUrl);
        cond.Headers.IfNoneMatch.Add(etag);
        Assert.Equal(HttpStatusCode.NotModified, (await c.SendAsync(cond)).StatusCode);
    }

    [Fact]
    public async Task Zip_upload_extracts_and_rejects_traversal()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();

        var ok = Zip(("site/index.html", "<p>zip</p>"), ("site/a/b.txt", "b"), ("__MACOSX/site/._index.html", "junk"), ("site/.DS_Store", "junk"));
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t, ok)), HttpStatusCode.Created);
        Assert.Equal("site", a.GetProperty("kind").GetString());
        Assert.Equal(2, a.GetProperty("files").GetInt32());
        var url = a.GetProperty("contentUrl").GetString()!;
        Assert.Equal("<p>zip</p>", await (await c.GetAsync(url)).Content.ReadAsStringAsync());

        // /a → /a/ když existuje a/index.html? tady ne, ale b.txt ano
        Assert.Equal("b", await (await c.GetAsync(url + "a/b.txt")).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync(url + "nic.txt")).StatusCode);

        var evil = Zip(("../../etc/passwd", "x"));
        var res = await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t, evil));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);

        var tooMany = Zip(Enumerable.Range(0, 60).Select(i => ($"f{i}.txt", "x")).ToArray());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t, tooMany))).StatusCode);
    }

    [Fact]
    public async Task Multipart_files_without_index_show_listing()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public&title=Fotky", t,
            TestApp.Multipart(("a.txt", "a"), ("<b>.txt", "b")))), HttpStatusCode.Created);
        Assert.Equal("files", a.GetProperty("kind").GetString());
        var html = await (await c.GetAsync(a.GetProperty("contentUrl").GetString())).Content.ReadAsStringAsync();
        Assert.Contains("Fotky", html);
        Assert.Contains("&lt;b&gt;.txt", html);
        Assert.DoesNotContain("<b>.txt", html);
    }

    [Fact]
    public async Task Path_mode_serves_under_c_with_sandbox()
    {
        await using var app = await TestApp.StartAsync(subdomain: false);
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t, TestApp.Multipart(Site))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        Assert.Equal($"{TestApp.AppUrl}/c/{slug}/", a.GetProperty("contentUrl").GetString());

        var noSlash = await c.GetAsync($"/c/{slug}");
        Assert.Equal(HttpStatusCode.MovedPermanently, noSlash.StatusCode);
        Assert.Equal($"{TestApp.AppUrl}/c/{slug}/", noSlash.Headers.Location!.ToString());

        var anon = await c.GetAsync($"/c/{slug}/");
        Assert.Equal(HttpStatusCode.Redirect, anon.StatusCode);

        var bob = app.Client();
        await TestApp.LoginAsync(bob, "bob");
        var grant = await bob.GetAsync($"/auth/grant?slug={slug}&r=%2F");
        var consume = await bob.GetAsync(grant.Headers.Location);
        var setCookie = consume.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith($"drop-v-{slug}=", setCookie);
        Assert.Contains($"path=/c/{slug}/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=none", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);

        var page = await bob.GetAsync($"/c/{slug}/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("sandbox allow-scripts", page.Headers.GetValues("Content-Security-Policy").Single());
        var css = await bob.GetAsync($"/c/{slug}/style.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.DoesNotContain("sandbox", css.Headers.GetValues("Content-Security-Policy").Single()); // jen frame-ancestors
        var svg = await bob.GetAsync($"/c/{slug}/img/dot.svg");
        Assert.Contains("sandbox allow-scripts", svg.Headers.GetValues("Content-Security-Policy").Single());

        // aplikace dál funguje vedle
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync("/")).StatusCode);

        // přístup přes jiné jméno serveru: odkazy i přesměrování zůstanou na tomtéž hostu
        var other = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"https://jiny-stroj:8443/api/v1/artifacts/{slug}", t)), HttpStatusCode.OK);
        Assert.Equal($"https://jiny-stroj:8443/c/{slug}/", other.GetProperty("artifact").GetProperty("contentUrl").GetString());
        Assert.Equal($"https://jiny-stroj:8443/a/{slug}", other.GetProperty("artifact").GetProperty("manageUrl").GetString());
        var anonOther = await c.GetAsync($"https://jiny-stroj:8443/c/{slug}/");
        Assert.StartsWith("https://jiny-stroj:8443/auth/grant?", anonOther.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Path_mode_over_plain_http_on_other_host()
    {
        // APP_URL=http://localhost, uživatel ale přijde přes jméno stroje bez HTTPS
        await using var app = await TestApp.StartAsync(subdomain: false, new() { ["DROP_APP_URL"] = "http://localhost:5000" });
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        c.BaseAddress = new Uri("http://david-homelab:32089");
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t, TestApp.Multipart(Site))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        Assert.Equal($"http://david-homelab:32089/c/{slug}/", a.GetProperty("contentUrl").GetString());

        await TestApp.LoginAsync(c, "eva");
        var g = await c.GetAsync($"/auth/grant?slug={slug}&r=%2F");
        Assert.StartsWith($"http://david-homelab:32089/c/{slug}/__drop/auth", g.Headers.Location!.OriginalString);
        var consume = await c.GetAsync(g.Headers.Location);
        var cookie = consume.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync($"/c/{slug}/")).StatusCode);
    }

    [Fact]
    public async Task Cookie_api_requires_csrf_and_tokens_only_from_web()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        await TestApp.LoginAsync(c, "carol");

        // bez CSRF hlavičky
        var noCsrf = await c.PostAsync("/api/v1/artifacts", TestApp.Multipart(("a.txt", "a")));
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);

        var csrf = await TestApp.CsrfAsync(c);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = TestApp.Multipart(("a.txt", "a")) };
        req.Headers.Add("X-Drop-CSRF", csrf);
        await TestApp.JsonAsync(await c.SendAsync(req), HttpStatusCode.Created);

        var tok = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tokens") { Content = JsonContent.Create(new { name = "ci", expires = "30d" }) };
        tok.Headers.Add("X-Drop-CSRF", csrf);
        var created = await TestApp.JsonAsync(await c.SendAsync(tok), HttpStatusCode.Created);
        var plain = created.GetProperty("token").GetString()!;
        Assert.StartsWith("drop_", plain);
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/me", plain)), HttpStatusCode.OK);

        // tokenem si další token nevyrobí
        var viaToken = TestApp.Request(HttpMethod.Post, "/api/v1/tokens", t, JsonContent.Create(new { name = "x" }));
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client().SendAsync(viaToken)).StatusCode);

        // zneplatnění
        var del = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/tokens/{created.GetProperty("id").GetString()}");
        del.Headers.Add("X-Drop-CSRF", csrf);
        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(del)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/me", plain))).StatusCode);
    }

    [Fact]
    public async Task Expired_artifact_is_gone()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public&expires=1d", t,
            TestApp.Multipart(("a.txt", "a")))), HttpStatusCode.Created);
        Assert.False(a.GetProperty("expiresAt").ValueKind == System.Text.Json.JsonValueKind.Null);

        var slug = a.GetProperty("id").GetString()!;
        var store = (Data.Store)app.Services.GetService(typeof(Data.Store))!;
        await using (var conn = await store.OpenAsync())
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE artifacts SET expires_at = 1 WHERE slug = $s";
            cmd.Parameters.AddWithValue("$s", slug);
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync(a.GetProperty("contentUrl").GetString())).StatusCode);
    }

    [Fact]
    public async Task Web_pages_render()
    {
        await using var app = await TestApp.StartAsync();
        var c = app.Client();
        Assert.Contains("Přihlásit se", await c.GetStringAsync("/"));
        await TestApp.LoginAsync(c, "dana", admin: true);
        var home = await c.GetStringAsync("/");
        Assert.Contains("Moje artefakty", home);
        Assert.Contains("správce", home);
        Assert.Contains("API tokeny", await c.GetStringAsync("/tokens"));

        var csrf = await TestApp.CsrfAsync(c);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = TestApp.Multipart(Site) };
        req.Headers.Add("X-Drop-CSRF", csrf);
        var slug = (await TestApp.JsonAsync(await c.SendAsync(req), HttpStatusCode.Created)).GetProperty("id").GetString();
        var detail = await c.GetStringAsync($"/a/{slug}");
        Assert.Contains("img/dot.svg", detail);
        Assert.Contains("Nahrát novou verzi", detail);
        Assert.Contains("<iframe", detail);
        Assert.DoesNotContain("<details class=\"card\" open", detail); // web: soubory sbalené

        // soubory (ne web): bez náhledu, seznam rozbalený
        var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = TestApp.Multipart(("a.txt", "a"), ("b.txt", "b")) };
        req2.Headers.Add("X-Drop-CSRF", csrf);
        var filesSlug = (await TestApp.JsonAsync(await c.SendAsync(req2), HttpStatusCode.Created)).GetProperty("id").GetString();
        var filesDetail = await c.GetStringAsync($"/a/{filesSlug}");
        Assert.DoesNotContain("<iframe", filesDetail);
        Assert.Contains("<details class=\"card\" open", filesDetail);
    }

    [Theory]
    [InlineData("https://drop.example.com", null, null, "Path", "https://drop.example.com/c/abc/")]
    [InlineData("https://drop.example.com", "dropcontent.example.com", null, "Subdomain", "https://abc.dropcontent.example.com/")]
    [InlineData("http://localhost:1234", null, null, "Path", "http://localhost:1234/c/abc/")]
    [InlineData("http://localhost:1234", "content.localhost", null, "Subdomain", "http://abc.content.localhost:1234/")]
    [InlineData("https://drop.example.com", null, "https://files.example.net/x", "Path", "https://files.example.net/x/abc/")]
    public void Content_url_configuration(string app, string? domain, string? contentUrl, string mode, string expected)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DROP_APP_URL"] = app, ["DROP_CONTENT_DOMAIN"] = domain, ["DROP_CONTENT_URL"] = contentUrl, ["DROP_DEV_AUTH"] = "true",
        }).Build();
        var o = DropOptions.FromConfiguration(cfg);
        Assert.Equal(mode, o.ContentMode.ToString());
        Assert.Equal(expected, new Content.ContentUrls(o, new Microsoft.AspNetCore.Http.HttpContextAccessor()).Root("abc"));
    }

    [Fact]
    public void Configuration_requires_auth_mode()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DROP_APP_URL"] = "https://x.test" }).Build();
        Assert.Throws<InvalidOperationException>(() => DropOptions.FromConfiguration(cfg));
    }

    private static ByteArrayContent Zip(params (string Path, string Content)[] files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        var body = new ByteArrayContent(ms.ToArray());
        body.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        return body;
    }
}
