using Microsoft.Extensions.DependencyInjection;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Drop.Auth;
using Drop.Config;
using Drop.Content;
using Drop.Data;
using Drop.Storage;
using Microsoft.Extensions.Configuration;

namespace Drop.Tests;

public sealed class DropTests
{
    private static readonly (string, string)[] Site =
    [
        ("dist/index.html", "<!doctype html><title>Zürich &amp; web</title><link rel=stylesheet href=style.css><h1>Hello</h1>"),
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
    public async Task Share_links_open_a_private_artifact_without_an_account()
    {
        await using var app = await TestApp.StartAsync();
        var (_, token) = await app.UserWithTokenAsync("alice");
        var owner = app.Client();
        var slug = (await TestApp.JsonAsync(await owner.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", token,
            TestApp.Multipart(Site))), HttpStatusCode.Created)).GetProperty("id").GetString()!;

        // Without the link, an anonymous person must sign in.
        var anon = app.Client();
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync($"/v/{slug}")).StatusCode);

        // A link without a password: the cookie of the viewer path, the viewer, then the content through the grant.
        var link = await TestApp.JsonAsync(await owner.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{slug}/links", token,
            JsonContent.Create(new { label = "Bob", expires = "7d" }))), HttpStatusCode.Created);
        var url = link.GetProperty("url").GetString()!;
        Assert.StartsWith($"{TestApp.AppUrl}/s/", url);
        Assert.False(link.GetProperty("password").GetBoolean());
        Assert.NotNull(link.GetProperty("expiresAt").GetString());

        var open = await anon.GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, open.StatusCode);
        Assert.Equal($"/v/{slug}", open.Headers.Location!.ToString());
        Assert.Contains($"path=/v/{slug}", open.Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
        var viewer = await anon.GetStringAsync($"/v/{slug}");
        Assert.Contains(url, viewer); // the copy button gives the share link, not the viewer link
        var frame = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(viewer, "<iframe[^>]+src=\"([^\"]+)\"").Groups[1].Value);
        Assert.Contains("/__drop/auth?t=", frame);
        var consume = await anon.GetAsync(frame);
        Assert.Equal(HttpStatusCode.Redirect, consume.StatusCode);
        var page = await anon.GetAsync($"https://{slug}.content.test/style.css");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("h1{color:red}", await page.Content.ReadAsStringAsync());
        // The cookie is only for this artifact.
        var slug2 = (await TestApp.JsonAsync(await owner.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", token,
            TestApp.Multipart(Site))), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync($"/v/{slug2}")).StatusCode);

        // A link with a password: a form first; a wrong password does not open it.
        var secret = await TestApp.JsonAsync(await owner.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{slug}/links", token,
            JsonContent.Create(new { password = "tajne-heslo" }))), HttpStatusCode.Created);
        var secretUrl = secret.GetProperty("url").GetString()!;
        Assert.True(secret.GetProperty("password").GetBoolean());
        var other = app.Client();
        var form = await other.GetStringAsync(secretUrl);
        Assert.Contains("type=\"password\"", form);
        Assert.DoesNotContain("Zürich", form); // no title before the password
        var csrf = System.Text.RegularExpressions.Regex.Match(form, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        async Task<HttpResponseMessage> Try(string password) => await other.PostAsync(secretUrl,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = password, ["__RequestVerificationToken"] = csrf }));
        var wrong = await Try("spatne");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("not correct", await wrong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync($"/v/{slug}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await Try("tajne-heslo")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync($"/v/{slug}")).StatusCode);

        // The owner sees the links with the number of uses; a different user cannot manage them.
        var links = await TestApp.JsonAsync(await owner.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}/links", token)), HttpStatusCode.OK);
        Assert.Equal(2, links.GetProperty("links").GetArrayLength());
        Assert.All(links.GetProperty("links").EnumerateArray(), l => Assert.Equal(1, l.GetProperty("uses").GetInt32()));
        var (_, bobToken) = await app.UserWithTokenAsync("bob");
        Assert.NotEqual(HttpStatusCode.Created, (await owner.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{slug}/links", bobToken,
            JsonContent.Create(new { })))).StatusCode);
        var web = app.Client();
        await TestApp.LoginAsync(web, "alice");
        var detail = await web.GetStringAsync($"/a/{slug}");
        Assert.Contains("Share links", detail);
        Assert.Contains(url, detail);

        // A revoke stops the access immediately, also with the cookie.
        var id = link.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await owner.SendAsync(TestApp.Request(HttpMethod.Delete, $"/api/v1/artifacts/{slug}/links/{id}", token))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync($"/v/{slug}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync($"https://{slug}.content.test/style.css")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(url)).StatusCode);
        Assert.Contains("does not work", await (await anon.GetAsync(url)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Profile_picture_from_the_identity_provider()
    {
        // A raster image becomes a 128 px square WebP; SVG, other schemes and bad data give no picture.
        using var source = new SkiaSharp.SKBitmap(300, 200);
        source.Erase(SkiaSharp.SKColors.Teal);
        using var png = SkiaSharp.SKImage.FromBitmap(source).Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var http = new HttpClient();
        var image = await Drop.Auth.Avatars.LoadAsync("data:image/png;base64," + Convert.ToBase64String(png.ToArray()), http, default);
        Assert.NotNull(image);
        using (var decoded = SkiaSharp.SKBitmap.Decode(image))
        {
            Assert.Equal((128, 128), (decoded.Width, decoded.Height));
        }

        Assert.Null(await Drop.Auth.Avatars.LoadAsync("data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>")), http, default));
        Assert.Null(await Drop.Auth.Avatars.LoadAsync("data:image/svg+xml,<svg/>", http, default));
        Assert.Null(await Drop.Auth.Avatars.LoadAsync("file:///etc/passwd", http, default));

        // The layout shows the picture after the sign-in; the image is only for signed-in users.
        await using var app = await TestApp.StartAsync();
        var store = app.Services.GetRequiredService<Drop.Data.Store>();
        var dana = await store.UpsertUserAsync("dev", "dana", "dana", "Dana", null, false);
        var version = await store.SetAvatarAsync(dana.Id, image);
        var c = app.Client();
        Assert.NotEqual(HttpStatusCode.OK, (await c.GetAsync($"/avatar/{dana.Id}")).StatusCode);
        await TestApp.LoginAsync(c, "Dana");
        Assert.Contains($"src=\"/avatar/{dana.Id}?v={version}\"", await c.GetStringAsync("/"));
        var res = await c.GetAsync($"/avatar/{dana.Id}?v={version}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("image/webp", res.Content.Headers.ContentType!.MediaType);

        // Without a picture, the layout shows the initial.
        await store.SetAvatarAsync(dana.Id, null);
        var e = app.Client();
        await TestApp.LoginAsync(e, "Dana");
        Assert.DoesNotContain("/avatar/", await e.GetStringAsync("/"));
        Assert.Equal(HttpStatusCode.NotFound, (await e.GetAsync($"/avatar/{dana.Id}")).StatusCode);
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
        Assert.Equal("private", created.GetProperty("visibility").GetString()); // the default is "only me"
        Assert.Equal("Zürich & web", created.GetProperty("title").GetString());
        Assert.Equal($"https://{slug}.content.test/", created.GetProperty("contentUrl").GetString());

        // A different user cannot see a private artifact; share it with signed-in users.
        var carol = app.Client();
        await TestApp.LoginAsync(carol, "carol");
        Assert.Equal(HttpStatusCode.Forbidden, (await carol.GetAsync($"/auth/grant?slug={slug}&r=%2F")).StatusCode);
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", token,
            JsonContent.Create(new { visibility = "users" }))), HttpStatusCode.OK);

        // Anonymous: redirect to the grant in the application.
        var anon = await c.GetAsync($"https://{slug}.content.test/style.css");
        Assert.Equal(HttpStatusCode.Redirect, anon.StatusCode);
        Assert.Equal($"{TestApp.AppUrl}/auth/grant?slug={slug}&r=%2Fstyle.css", anon.Headers.Location!.ToString());

        // An API token also works directly on the content.
        var css = await c.SendAsync(TestApp.Request(HttpMethod.Get, $"https://{slug}.content.test/style.css", token));
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css; charset=utf-8", css.Content.Headers.ContentType!.ToString());
        Assert.Equal("nosniff", css.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.DoesNotContain("sandbox", css.Headers.GetValues("Content-Security-Policy").Single()); // only frame-ancestors

        // Browser: sign-in, then grant, then cookie on the subdomain, then content.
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
        Assert.Contains("<h1>Hello</h1>", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"https://{slug}.content.test/img/dot.svg")).StatusCode);

        // A forged grant for a different artifact fails.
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

        // the viewer with the iframe; a public artifact opens without a sign-in
        var view = await c.GetAsync($"/v/{slug}");
        Assert.Equal(HttpStatusCode.OK, view.StatusCode);
        var html = await view.Content.ReadAsStringAsync();
        Assert.Contains($"<iframe class=\"vframe\" src=\"{content}\"", html);
        Assert.DoesNotContain("allow-top-navigation", html);
        Assert.DoesNotContain("class=\"foot\"", html);                    // no footer in the viewer
        Assert.Contains("frame-src 'self' https://*.content.test", view.Headers.GetValues("Content-Security-Policy").Single());

        // a direct navigation to the content goes to the viewer, also with a path in the artifact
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
        var deep = await c.SendAsync(Nav(content + "style.css?x=1", "document"));
        Assert.Equal($"{TestApp.AppUrl}/v/{slug}?p=%2Fstyle.css%3Fx%3D1", deep.Headers.Location!.OriginalString);
        var deepView = await (await c.GetAsync(deep.Headers.Location)).Content.ReadAsStringAsync();
        Assert.Contains($"src=\"{content}style.css?x=1\"", deepView);

        // no change in the iframe, for subresources and for curl
        var inFrame = await c.SendAsync(Nav(content, "iframe"));
        Assert.Equal(HttpStatusCode.OK, inFrame.StatusCode);
        Assert.Equal($"frame-ancestors {TestApp.AppUrl}", inFrame.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Nav(content + "style.css", "style"))).StatusCode);

        // download: no redirect, an attachment
        var dl = await c.SendAsync(Nav(content + "style.css?download=1", "document"));
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("attachment", dl.Content.Headers.ContentDisposition!.DispositionType);

        // the sandbox only for active content: yes for the site, no for CSS or an image
        Assert.Contains("sandbox=\"allow-scripts", html);
        Assert.DoesNotContain("sandbox=", await (await c.GetAsync($"/v/{slug}?p=%2Fstyle.css")).Content.ReadAsStringAsync());

        // the inner path must not leave the artifact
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
            TestApp.Multipart(("photo1.png", "png1"), ("photo2.jpg", "jpg2"), ("notes.txt", "<b>hello</b>"), ("song.mp3", "mp3"),
                ("report.pdf", "%PDF"), ("data.bin", "bin"), ("page.html", "<script>alert(1)</script>")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        Assert.Equal("files", a.GetProperty("kind").GetString());

        var html = await c.GetStringAsync($"/v/{slug}");
        Assert.DoesNotContain("<iframe", html);
        Assert.Contains("class=\"gallery\"", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "data-lightbox").Count);
        Assert.Contains("&lt;b&gt;hello&lt;/b&gt;", html);          // the text is escaped
        Assert.Contains("/highlight.css", html);                      // page.html shows as highlighted source code
        Assert.Contains("<audio", html);
        Assert.Contains($"/v/{slug}?p=%2Freport.pdf", html);       // a PDF opens alone in the viewer
        Assert.Contains($"/v/{slug}/zip", html);

        // an image goes inline with the sandbox; HTML and binary files only as an attachment
        var img = await c.GetAsync($"/v/{slug}/f/photo1.png");
        Assert.Equal(HttpStatusCode.OK, img.StatusCode);
        Assert.Null(img.Content.Headers.ContentDisposition);
        Assert.Contains("sandbox", img.Headers.GetValues("Content-Security-Policy").Single());
        var page = await c.GetAsync($"/v/{slug}/f/page.html");
        Assert.Equal("attachment", page.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("sandbox", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("attachment", (await c.GetAsync($"/v/{slug}/f/photo1.png?download=1")).Content.Headers.ContentDisposition!.DispositionType);

        // a zip with all files
        var zipRes = await c.GetAsync($"/v/{slug}/zip");
        Assert.Equal("application/zip", zipRes.Content.Headers.ContentType!.MediaType);
        using var zip = new ZipArchive(await zipRes.Content.ReadAsStreamAsync());
        Assert.Equal(7, zip.Entries.Count);

        // private: nothing without a sign-in
        var p = TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", t, JsonContent.Create(new { visibility = "private" }));
        await TestApp.JsonAsync(await c.SendAsync(p), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/v/{slug}/f/photo1.png")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/v/{slug}/zip")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/v/{slug}/f/photo1.png", t))).StatusCode);
    }

    [Fact]
    public async Task Gallery_uses_small_previews_for_large_images()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();

        static byte[] Png(int w, int h)
        {
            using var bmp = new SkiaSharp.SKBitmap(w, h);
            using (var canvas = new SkiaSharp.SKCanvas(bmp))
            {
                canvas.Clear(SkiaSharp.SKColors.SteelBlue);
            }

            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            return img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90).ToArray();
        }

        var m = new MultipartFormDataContent
        {
            { new ByteArrayContent(Png(2000, 1000)), "files", "big.png" },
            { new ByteArrayContent(Png(300, 200)), "files", "small.png" },
        };
        var slug = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t, m)), HttpStatusCode.Created))
            .GetProperty("id").GetString();

        var html = await c.GetStringAsync($"/v/{slug}");
        Assert.Contains($"src=\"/v/{slug}/t/big.png\"", html);
        Assert.Contains($"href=\"/v/{slug}/f/big.png\"", html); // the lightbox uses the original

        var thumb = await c.GetAsync($"/v/{slug}/t/big.png");
        Assert.Equal(HttpStatusCode.OK, thumb.StatusCode);
        Assert.Equal("image/webp", thumb.Content.Headers.ContentType!.MediaType);
        using var decoded = SkiaSharp.SKBitmap.Decode(await thumb.Content.ReadAsByteArrayAsync());
        Assert.Equal(Content.Thumbnails.MaxSize, decoded.Width);
        Assert.Equal(Content.Thumbnails.MaxSize / 2, decoded.Height);

        var small = await c.GetAsync($"/v/{slug}/t/small.png");
        Assert.Equal(HttpStatusCode.Redirect, small.StatusCode);
        Assert.Equal($"/v/{slug}/f/small.png", small.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Source_code_gets_syntax_highlighting()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var slug = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("Program.cs", "// <script>\nvar x = \"a\";"), ("notes.txt", "plain")))), HttpStatusCode.Created)).GetProperty("id").GetString();
        var html = await c.GetStringAsync($"/v/{slug}");
        Assert.Contains("<link rel=\"stylesheet\" href=\"/highlight.css\">", html);
        Assert.Contains("class=\"code\"", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("// <script>", html);
        var css = await c.GetAsync("/highlight.css");
        Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
        var cssText = await css.Content.ReadAsStringAsync();
        Assert.Contains("prefers-color-scheme: dark", cssText);
        Assert.DoesNotContain("body", cssText); // the page keeps its own background
    }

    [Fact]
    public async Task Previews_for_tables_json_notebooks_and_diagrams()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var notebook = """
            {"cells": [
              {"cell_type": "markdown", "source": ["# Analysis\n", "<script>x</script>"]},
              {"cell_type": "code", "execution_count": 3, "source": "print('hi')",
               "outputs": [{"output_type": "stream", "name": "stdout", "text": ["hi\n"]},
                           {"output_type": "display_data", "data": {"text/html": "<script>bad()</script>", "text/plain": "a table", "image/png": "iVBORw0KGgo="}},
                           {"output_type": "error", "ename": "ValueError", "evalue": "x", "traceback": ["\u001b[31mValueError\u001b[0m: x"]}]}],
             "metadata": {"kernelspec": {"language": "python"}}, "nbformat": 4}
            """;
        var slug = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(
                ("data.csv", "name;amount\n\"Smith, J.\";12,5\n<b>x</b>;3\n"),
                ("data.json", "{\"a\":[1,2],\"b\":{\"c\":\"" + new string('x', 300) + "\"}}"),
                ("log.jsonl", "{\"n\":1}\n{\"n\":2}\n"),
                ("flow.mmd", "graph TD; A-->B"),
                ("readme.md", "```mermaid\ngraph LR; X-->Y\n```"),
                ("analysis.ipynb", notebook)))), HttpStatusCode.Created)).GetProperty("id").GetString();
        var res = await c.GetAsync($"/v/{slug}");
        var html = await res.Content.ReadAsStringAsync();

        // CSV: a table with the separator from the first line, quotes, numbers to the right, encoded HTML
        Assert.Contains("<th>name</th><th>amount</th>", html);
        Assert.Contains("<td>Smith, J.</td><td class=\"n\">12,5</td>", html);
        Assert.Contains("&lt;b&gt;x&lt;/b&gt;", html);
        // JSON on one long line gets indentation; JSON Lines: each record
        Assert.Matches("\\n\\s+<span[^>]*>&quot;a&quot;", html.Replace("\r", ""));
        // Mermaid: a .mmd file and a block in Markdown; the page loads the script and permits inline styles
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "class=\"language-mermaid\"").Count);
        Assert.Contains("data-mermaid=\"/vendor/mermaid-", html);
        Assert.Contains("style-src 'self' 'unsafe-inline'", res.Headers.GetValues("Content-Security-Policy").Single());
        // the notebook: Markdown, code, the text output, an image; no HTML output and no ANSI codes
        Assert.Contains("<h1 id=\"analysis\">Analysis</h1>", html);
        Assert.Contains("<div class=\"nb-prompt\">[3]</div>", html);
        Assert.Contains("<pre class=\"nb-out\">hi", html);
        Assert.Contains("src=\"data:image/png;base64,iVBORw0KGgo=\"", html);
        Assert.DoesNotContain("bad()", html);
        Assert.DoesNotContain("<script>x", html);
        Assert.Contains("ValueError: x", html);

        var script = await c.GetAsync(Content.Previews.MermaidUrl);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("mermaid", await script.Content.ReadAsStringAsync());

        // a page without a diagram keeps the strict style policy
        var plain = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("a.txt", "a"), ("b.txt", "b")))), HttpStatusCode.Created)).GetProperty("id").GetString();
        var plainRes = await c.GetAsync($"/v/{plain}");
        Assert.DoesNotContain("unsafe-inline", plainRes.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotContain("data-mermaid=\"/", await plainRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Markdown_is_rendered_without_active_content()
    {
        var html = Content.MarkdownView.ToHtml(
            "# Title\n\n<script>alert(1)</script>\n\n[x](javascript:alert(1)) [web](https://example.com) [doc](other.md)\n\n" +
            "![pic](img/a.png) ![remote](https://example.com/a.png) [out](../../etc/passwd)\n\n| a | b |\n|---|---|\n| 1 | 2 |",
            "abc", "docs/readme.md");
        Assert.Contains("<h1 id=\"title\">Title</h1>", html);
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("javascript:", html);
        Assert.Contains("href=\"https://example.com\"", html);
        Assert.Contains("href=\"/v/abc?p=%2Fdocs%2Fother.md\"", html);
        Assert.Contains("src=\"/v/abc/f/docs/img/a.png\"", html);
        Assert.DoesNotContain("src=\"https://example.com/a.png\"", html);
        Assert.DoesNotContain("passwd", html.Split("href=").Skip(1).Select(h => h.Split('"')[1]).Aggregate("", (x, y) => x + y));
        Assert.Contains("<table>", html);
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
            TestApp.Multipart(("secret.txt", "psst")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        var file = $"https://{slug}.content.test/secret.txt";

        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, bob))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, alice))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, file, admin))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}", bob))).StatusCode);

        // bob must not change the artifact of a different user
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

        // delete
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
    public async Task Unknown_page_paths_show_the_entry_unless_the_site_has_a_404_page()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "app"), ("main.js", "js")))), HttpStatusCode.Created);
        var url = a.GetProperty("contentUrl").GetString()!;

        HttpRequestMessage Page(string path, string dest = "document")
        {
            var r = new HttpRequestMessage(HttpMethod.Get, url + path);
            r.Headers.Add("Sec-Fetch-Dest", dest);
            return r;
        }

        var page = await c.SendAsync(Page("users/42/edit"));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("app", await page.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(Page("missing.js"))).StatusCode);          // a file with an extension
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(Page("api/data", "empty"))).StatusCode);  // a fetch, not a page

        // a site with its own 404 page gets it
        var slug = a.GetProperty("id").GetString();
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, $"/api/v1/artifacts/{slug}", t,
            TestApp.Multipart(("index.html", "app"), ("404.html", "not here")))), HttpStatusCode.OK);
        var missing = await c.SendAsync(Page("users/42/edit"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not here", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_image_link_in_the_viewer_iframe_gets_a_page_that_fits_the_image()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "<a href=\"shots/a b.png\">"), ("shots/a b.png", "png")))), HttpStatusCode.Created);
        var url = a.GetProperty("contentUrl").GetString()! + "shots/a%20b.png";

        async Task<HttpResponseMessage> Get(string dest, string query = "")
        {
            var r = new HttpRequestMessage(HttpMethod.Get, url + query);
            r.Headers.Add("Sec-Fetch-Dest", dest);
            return await c.SendAsync(r);
        }

        var page = await Get("iframe");
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Sec-Fetch-Dest", page.Headers.Vary);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<img src=\"a%20b.png\"", html);
        Assert.Contains("max-width:100%", html);
        Assert.Contains("history.back()", html); // a way back to the site page
        Assert.Contains("max-height:100vh", html); // a tall image fits on a wide screen

        // a link with target="_blank" (a new tab) shows the image itself on the application origin, without the viewer
        var tab = new HttpRequestMessage(HttpMethod.Get, url);
        tab.Headers.Add("Sec-Fetch-Dest", "document");
        tab.Headers.Add("Sec-Fetch-Mode", "navigate");
        var redirect = await c.SendAsync(tab);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.EndsWith($"/v/{a.GetProperty("id").GetString()}/f/shots/a%20b.png", redirect.Headers.Location!.OriginalString);

        // the image itself, the main window and a download get the file
        foreach (var r in new[] { await Get("image"), await Get("document"), await Get("iframe", "?download") })
        {
            Assert.Equal("image/png", r.Content.Headers.ContentType?.MediaType);
            Assert.Equal("png", await r.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Sites_keep_shared_data_that_only_the_site_can_change()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t,
            TestApp.Multipart(("index.html", "<script src=/__drop/data.js></script>")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        var data = a.GetProperty("contentUrl").GetString()! + "__drop/data";

        static StringContent Json(string s) => new(s, Encoding.UTF8, "application/json");
        HttpRequestMessage Req(HttpMethod m, string url, HttpContent? body = null, string? token = null, string site = "same-origin")
        {
            var r = TestApp.Request(m, url, token, body);
            r.Headers.Add("Sec-Fetch-Site", site);
            return r;
        }

        // the client script
        var script = await c.GetAsync(a.GetProperty("contentUrl").GetString() + "__drop/data.js");
        Assert.Contains("window.drop", await script.Content.ReadAsStringAsync());

        // a private site: without access, no data
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(Req(HttpMethod.Get, data))).StatusCode);

        var saved = await c.SendAsync(Req(HttpMethod.Put, data + "/settings", Json("{ \"rows\": 5, \"title\": \"Tombola\" }"), t));
        await TestApp.JsonAsync(saved, HttpStatusCode.OK);
        var etag = saved.Headers.ETag!.Tag;

        var read = await c.SendAsync(Req(HttpMethod.Get, data + "/settings", token: t));
        Assert.Equal("{\"rows\":5,\"title\":\"Tombola\"}", await read.Content.ReadAsStringAsync());
        Assert.Equal(etag, read.Headers.ETag!.Tag);

        // a change after a change of another user: 412; with the current ETag: OK
        var change = Req(HttpMethod.Put, data + "/settings", Json("{\"rows\":6}"), t);
        change.Headers.TryAddWithoutValidation("If-Match", etag);
        await TestApp.JsonAsync(await c.SendAsync(change), HttpStatusCode.OK);
        var stale = Req(HttpMethod.Put, data + "/settings", Json("{\"rows\":7}"), t);
        stale.Headers.TryAddWithoutValidation("If-Match", etag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await c.SendAsync(stale)).StatusCode);

        // only the site itself can change the data, and only JSON
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Req(HttpMethod.Put, data + "/x", Json("1"), t, "same-site"))).StatusCode);
        var form = await c.SendAsync(Req(HttpMethod.Put, data + "/x", new StringContent("a=1", Encoding.UTF8, "text/plain"), t));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, form.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Req(HttpMethod.Put, data + "/x", Json("{oops"), t))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await c.SendAsync(Req(HttpMethod.Put, data + "/big", Json("\"" + new string('a', 70_000) + "\""), t))).StatusCode);

        // all data, and a watch that asks for changes after a revision
        var all = await TestApp.JsonAsync(await c.SendAsync(Req(HttpMethod.Get, data, token: t)), HttpStatusCode.OK);
        Assert.Equal(6, all.GetProperty("data").GetProperty("settings").GetProperty("rows").GetInt32());
        var rev = all.GetProperty("rev").GetInt64();
        var same = await TestApp.JsonAsync(await c.SendAsync(Req(HttpMethod.Get, $"{data}?since={rev}", token: t)), HttpStatusCode.OK);
        Assert.False(same.TryGetProperty("data", out _));

        var me = await TestApp.JsonAsync(await c.SendAsync(Req(HttpMethod.Get, a.GetProperty("contentUrl").GetString() + "__drop/me", token: t)), HttpStatusCode.OK);
        Assert.Equal("alice", me.GetProperty("user").GetProperty("name").GetString());
        Assert.True(me.GetProperty("canWrite").GetBoolean());

        // the API with a token: read, change, delete
        var api = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}/data", t)), HttpStatusCode.OK);
        Assert.Equal("settings", api.GetProperty("items")[0].GetProperty("key").GetString());
        Assert.Equal("alice", api.GetProperty("items")[0].GetProperty("updatedBy").GetString());
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, $"/api/v1/artifacts/{slug}/data/prizes/list", t, Json("[1,2]"))), HttpStatusCode.OK);
        Assert.Equal("[1,2]", await (await c.SendAsync(Req(HttpMethod.Get, data + "/prizes/list", token: t))).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(TestApp.Request(HttpMethod.Delete, $"/api/v1/artifacts/{slug}/data/prizes/list", t))).StatusCode);

        // a new version keeps the data
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, $"/api/v1/artifacts/{slug}", t,
            TestApp.Multipart(("index.html", "v2")))), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Req(HttpMethod.Get, data + "/settings", token: t))).StatusCode);

        // the artifact page shows the data and gives a download
        await TestApp.LoginAsync(c, "alice");
        Assert.Contains("data-key\">settings<", await c.GetStringAsync($"/a/{slug}"));
        Assert.Contains("\"settings\":{\"rows\":6}", await c.GetStringAsync($"/a/{slug}?handler=Data"));

        // the deletion of all data
        var cleared = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Delete, $"/api/v1/artifacts/{slug}/data", t)), HttpStatusCode.OK);
        Assert.Equal(1, cleared.GetProperty("deleted").GetInt32());

        // a public site: also a person without a sign-in can change the data
        var pub = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "x")))), HttpStatusCode.Created);
        var anon = app.Client();
        var pubData = pub.GetProperty("contentUrl").GetString()! + "__drop/data/votes";
        await TestApp.JsonAsync(await anon.SendAsync(Req(HttpMethod.Put, pubData, Json("3"))), HttpStatusCode.OK);
        Assert.Equal("3", await (await anon.SendAsync(Req(HttpMethod.Get, pubData))).Content.ReadAsStringAsync());
    }

    [Fact]
    public void Share_link_visitors_of_a_private_site_can_only_read_its_data()
    {
        var a = new ArtifactRow { OwnerId = "o", Visibility = Visibility.Private };
        Assert.False(SiteData.CanWrite(null, a));
        Assert.True(SiteData.CanWrite(new CurrentUser("o", "Owner", false, false), a));
        Assert.False(SiteData.CanWrite(new CurrentUser("x", "Other", false, false), a));
        Assert.True(SiteData.CanWrite(new CurrentUser("x", "Other", false, false), new ArtifactRow { OwnerId = "o", Visibility = Visibility.Users }));
        Assert.True(SiteData.CanWrite(null, new ArtifactRow { OwnerId = "o", Visibility = Visibility.Public }));
    }

    [Fact]
    public async Task Older_versions_can_be_shown_and_restored()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "one"), ("css/a.css", "a1")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        var url = a.GetProperty("contentUrl").GetString()!;
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, $"/api/v1/artifacts/{slug}", t,
            TestApp.Multipart(("index.html", "two"), ("css/a.css", "a2")))), HttpStatusCode.OK);

        Assert.Equal("two", await c.GetStringAsync(url));
        Assert.Equal("one", await c.GetStringAsync(url + "__drop/v/1/"));
        Assert.Equal("a1", await c.GetStringAsync(url + "__drop/v/1/css/a.css")); // relative paths stay in the version
        Assert.Equal(HttpStatusCode.MovedPermanently, (await c.GetAsync(url + "__drop/v/1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync(url + "__drop/v/9/")).StatusCode);

        var view = await c.GetStringAsync($"/v/{slug}?version=1");
        Assert.Contains("class=\"vversion\"", view);
        Assert.Contains($"src=\"{url}__drop/v/1/\"", view);
        Assert.Equal("a1", await c.GetStringAsync($"/v/{slug}/f/css/a.css?ver=1&download=1"));

        var restored = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{slug}/versions/1/restore", t)), HttpStatusCode.OK);
        Assert.Equal(3, restored.GetProperty("version").GetInt32());
        Assert.Equal("one", await c.GetStringAsync(url));
        Assert.Equal("two", await c.GetStringAsync(url + "__drop/v/2/"));

        // the viewer asks for the current version; an older version does not ask
        Assert.Contains("\"version\":3", await c.GetStringAsync($"/v/{slug}/state"));
        Assert.Contains("data-version=\"3\"", await c.GetStringAsync($"/v/{slug}"));
        Assert.DoesNotContain("data-version-check", await c.GetStringAsync($"/v/{slug}?version=1"));
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/v/nothere123/state")).StatusCode);
    }

    [Fact]
    public async Task Viewer_counts_the_views_of_other_persons()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "x")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;

        await c.GetStringAsync($"/v/{slug}");
        await c.GetStringAsync($"/v/{slug}");
        var prefetch = new HttpRequestMessage(HttpMethod.Get, $"/v/{slug}");
        prefetch.Headers.Add("Sec-Purpose", "prefetch");
        await c.SendAsync(prefetch); // a preload of the browser does not count

        var detail = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}", t)), HttpStatusCode.OK);
        var views = detail.GetProperty("views");
        Assert.Equal(2, views.GetProperty("total").GetInt64());
        Assert.Equal(2, views.GetProperty("last7Days").GetInt64());

        var (_, bob) = await app.UserWithTokenAsync("bob");
        var other = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}", bob)), HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, other.GetProperty("views").ValueKind);
    }

    [Fact]
    public async Task Backup_and_restore_keep_the_artifacts()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public", t,
            TestApp.Multipart(("index.html", "saved"), ("img/a.txt", "aaa")))), HttpStatusCode.Created);
        var slug = a.GetProperty("id").GetString()!;
        var data = app.Services.GetRequiredService<DropOptions>().DataDir;

        var dir = Directory.CreateTempSubdirectory("drop-backup-test").FullName;
        try
        {
            var r = await Backup.CreateAsync(data, Path.Combine(dir, "b.tar.gz"));
            Assert.Equal(2, r.Blobs);

            var target = Path.Combine(dir, "data");
            Assert.True(await Backup.RestoreAsync(r.Path, target, force: false) >= 3);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Backup.RestoreAsync(r.Path, target, force: false)); // the data exists
            await Backup.RestoreAsync(r.Path, target, force: true);

            await using var c2 = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(target, "drop.db")};Pooling=False");
            await c2.OpenAsync();
            Assert.Equal(1L, await Dapper.SqlMapper.ExecuteScalarAsync<long>(c2, "SELECT COUNT(*) FROM artifacts WHERE slug = @slug", new { slug }));
            Assert.Equal(2, Directory.EnumerateFiles(Path.Combine(target, "blobs"), "*", SearchOption.AllDirectories).Count());
            Assert.True(Directory.EnumerateFiles(Path.Combine(target, "keys")).Any());

            await File.WriteAllTextAsync(Path.Combine(dir, "bad.tar.gz"), "not an archive");
            await Assert.ThrowsAnyAsync<Exception>(() => Backup.RestoreAsync(Path.Combine(dir, "bad.tar.gz"), Path.Combine(dir, "other"), force: false));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Search_finds_words_in_the_content_of_the_current_version()
    {
        await using var app = await TestApp.StartAsync();
        var (_, alice) = await app.UserWithTokenAsync("alice");
        var (_, bob) = await app.UserWithTokenAsync("bob");
        var c = app.Client();
        async Task<string[]> Find(string q, string token) =>
            (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/artifacts?q=" + Uri.EscapeDataString(q), token)), HttpStatusCode.OK))
                .GetProperty("artifacts").EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToArray();

        var site = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?title=Quarter", alice,
            TestApp.Multipart(("index.html", "<html><head><style>.zebra{}</style><script>var giraffe = 1;</script></head><body><p>Revenue grew in Prost\u011bjov &amp; Brno</p></body></html>")))),
            HttpStatusCode.Created)).GetProperty("id").GetString()!;
        var notes = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", alice,
            TestApp.Multipart(("notes.md", "# Meeting\nThe budget for the playground is ready."), ("photo.png", "not text")))),
            HttpStatusCode.Created)).GetProperty("id").GetString()!;

        Assert.Equal([site], await Find("revenue", alice));
        Assert.Equal([site], await Find("prostejov", alice)); // without the diacritics
        Assert.Equal([site], await Find("brn", alice));        // a prefix
        Assert.Empty(await Find("giraffe", alice));            // scripts and styles are not text
        Assert.Empty(await Find("zebra", alice));
        Assert.Equal([notes], await Find("budget playground", alice));
        Assert.Empty(await Find("budget revenue", alice));     // all words must occur in one file
        Assert.Equal([site], await Find("Quarter", alice));     // the title still works
        Assert.Empty(await Find("revenue", bob));               // only own artifacts
        await Find("\"budget\" OR NEAR(", alice); // the FTS5 syntax in the text does not cause an error

        // a new version replaces the text
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, $"/api/v1/artifacts/{notes}", alice,
            TestApp.Multipart(("notes.md", "The swimming pool is closed.")))), HttpStatusCode.OK);
        Assert.Empty(await Find("budget", alice));
        Assert.Equal([notes], await Find("swimming", alice));

        // the web list shows where the words are
        var web = app.Client();
        await TestApp.LoginAsync(web, "alice");
        var html = await web.GetStringAsync("/?q=swimming");
        Assert.Contains("notes.md", html);
        Assert.Contains("<mark>swimming</mark>", html);
    }

    [Fact]
    public async Task Admins_see_the_activity_log()
    {
        await using var app = await TestApp.StartAsync();
        var (alice, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var slug = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?title=Logged", t,
            TestApp.Multipart(("a.txt", "a")))), HttpStatusCode.Created)).GetProperty("id").GetString();
        var link = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{slug}/links", t,
            JsonContent.Create(new { label = "for Bob" }))), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Redirect, (await app.Client().GetAsync(new Uri(link.GetProperty("url").GetString()!).PathAndQuery)).StatusCode);

        var user = app.Client();
        await TestApp.LoginAsync(user, "bob");
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync("/admin/audit")).StatusCode);

        var admin = app.Client();
        await TestApp.LoginAsync(admin, "root", admin: true);
        var html = await admin.GetStringAsync("/admin/audit");
        Assert.Contains("Uploaded a new artifact", html);
        Assert.Contains($"href=\"/a/{slug}\"", html);
        Assert.Contains("Somebody opened a share link", html);
        Assert.Contains("(for Bob)", html);
        Assert.Contains("Signed in", html);

        var shares = await admin.GetStringAsync("/admin/audit?group=share");
        Assert.Contains("Created a share link", shares);
        Assert.DoesNotContain("Uploaded a new artifact", shares);
        var byAlice = await admin.GetStringAsync($"/admin/audit?user={alice.Id}");
        Assert.Contains("Uploaded a new artifact", byAlice);
        Assert.DoesNotContain("Signed in", byAlice);
        Assert.Contains("Show all activity", await admin.GetStringAsync("/admin"));
    }

    [Fact]
    public async Task Link_previews_for_chat_applications()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var m = new MultipartFormDataContent { { new ByteArrayContent(png), "files", "photo.png" } };
        var pub = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public&title=Holiday", t, m)),
            HttpStatusCode.Created)).GetProperty("id").GetString();
        var html = await c.GetStringAsync($"/v/{pub}");
        Assert.Contains("<meta property=\"og:title\" content=\"Holiday\">", html);
        Assert.Contains($"<meta property=\"og:image\" content=\"{TestApp.AppUrl}/v/{pub}/t/photo.png\">", html);

        // a private artifact has no preview data
        var priv = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?title=Secret", t,
            new MultipartFormDataContent { { new ByteArrayContent(png), "files", "photo.png" } })), HttpStatusCode.Created)).GetProperty("id").GetString();
        var plain = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{priv}/links", t,
            JsonContent.Create(new { }))), HttpStatusCode.Created)).GetProperty("url").GetString()!;
        var locked = (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, $"/api/v1/artifacts/{priv}/links", t,
            JsonContent.Create(new { password = "pw" }))), HttpStatusCode.Created)).GetProperty("url").GetString()!;

        HttpRequestMessage Bot(string url)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, new Uri(url).PathAndQuery);
            r.Headers.UserAgent.ParseAdd("WhatsApp/2.23.20.0");
            return r;
        }

        // the robot gets the preview of a share link, but it does not open the link
        var bot = app.Client();
        var res = await bot.SendAsync(Bot(plain));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var page = await res.Content.ReadAsStringAsync();
        Assert.Contains("<meta property=\"og:title\" content=\"Secret\">", page);
        Assert.Contains($"content=\"{plain}/image\"", page);
        Assert.DoesNotContain(res.Headers.TryGetValues("Set-Cookie", out var set) ? set : [], v => v.StartsWith("drop-share="));
        Assert.Equal("image/png", (await bot.SendAsync(Bot(plain + "/image"))).Content.Headers.ContentType!.MediaType);
        var links = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{priv}/links", t)), HttpStatusCode.OK);
        Assert.All(links.GetProperty("links").EnumerateArray(), l => Assert.Equal(0, l.GetProperty("uses").GetInt32()));

        // with a password: no title and no image
        var lockedPage = await (await bot.SendAsync(Bot(locked))).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Secret", lockedPage);
        Assert.Contains("<meta property=\"og:title\" content=\"Protected link\">", lockedPage);
        Assert.Equal(HttpStatusCode.NotFound, (await bot.SendAsync(Bot(locked + "/image"))).StatusCode);

        // a person still goes to the viewer
        Assert.Equal(HttpStatusCode.Redirect, (await app.Client().GetAsync(new Uri(plain).PathAndQuery)).StatusCode);
    }

    [Fact]
    public async Task Tags_are_private_to_the_owner_and_filter_the_list()
    {
        await using var app = await TestApp.StartAsync();
        var (_, alice) = await app.UserWithTokenAsync("alice");
        var (_, bob) = await app.UserWithTokenAsync("bob");
        var (_, admin) = await app.UserWithTokenAsync("root", admin: true);
        var c = app.Client();

        // a tag with a description, then uploads with tags (a new name creates a tag)
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/tags", alice,
            JsonContent.Create(new { name = "report", description = "Weekly reports for the team" }))), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Conflict, (await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/tags", alice,
            JsonContent.Create(new { name = "REPORT" })))).StatusCode);
        var r1 = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=users&tags=Report,2026", alice,
            TestApp.Multipart(("a.txt", "a")))), HttpStatusCode.Created);
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?tag=2026", alice,
            TestApp.Multipart(("b.txt", "b")))), HttpStatusCode.Created);
        var slug = r1.GetProperty("id").GetString();
        Assert.Equal(["2026", "report"], r1.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).ToArray());

        var tags = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/tags", alice)), HttpStatusCode.OK);
        var list = tags.GetProperty("tags").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x);
        Assert.Equal(2, list["2026"].GetProperty("artifacts").GetInt32());
        Assert.Equal("Weekly reports for the team", list["report"].GetProperty("description").GetString());

        // filter: all tags must match
        async Task<int> Count(string query, string token) =>
            (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/artifacts" + query, token)), HttpStatusCode.OK))
                .GetProperty("artifacts").GetArrayLength();
        Assert.Equal(2, await Count("?tag=2026", alice));
        Assert.Equal(1, await Count("?tag=2026&tag=report", alice));

        // each user has own tags: bob and the admin do not see the tags of alice
        Assert.Equal(0, (await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, "/api/v1/tags", bob)), HttpStatusCode.OK)).GetProperty("tags").GetArrayLength());
        var seenByBob = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{slug}", bob)), HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, seenByBob.GetProperty("artifact").GetProperty("tags").ValueKind);
        Assert.Equal(0, await Count("?tag=report&all=true", admin));
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", admin,
            JsonContent.Create(new { tags = new[] { "x" } })))).StatusCode);

        // bob can have a tag with the same name
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/tags", bob, JsonContent.Create(new { name = "report" }))), HttpStatusCode.Created);

        // change and delete
        var patched = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Patch, $"/api/v1/artifacts/{slug}", alice,
            JsonContent.Create(new { tags = new[] { "report" } }))), HttpStatusCode.OK);
        Assert.Equal(["report"], patched.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).ToArray());
        await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Patch, "/api/v1/tags/report", alice,
            JsonContent.Create(new { description = "Reports" }))), HttpStatusCode.OK);

        // the web pages show the description as the tooltip of the tag badge
        var web = app.Client();
        await TestApp.LoginAsync(web, "alice");
        Assert.Contains("title=\"Reports\">report</a>", await web.GetStringAsync("/"));
        Assert.Contains("title=\"Reports\">report</a>", await web.GetStringAsync($"/a/{slug}"));

        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(TestApp.Request(HttpMethod.Delete, "/api/v1/tags/report", alice))).StatusCode);
        Assert.Equal(0, await Count("?tag=report", alice));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/tags", alice,
            JsonContent.Create(new { name = "a,b" })))).StatusCode);
    }

    [Fact]
    public async Task Mcp_tools_publish_and_use_tags()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();

        async Task<System.Text.Json.JsonElement> Rpc(string method, object? args = null, string? token = null)
        {
            var req = TestApp.Request(HttpMethod.Post, "/mcp", token ?? t, JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = args ?? new { } }));
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.Accept.ParseAdd("text/event-stream");
            var res = await c.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            Assert.True(res.IsSuccessStatusCode, body);
            var json = body.StartsWith("{") ? body : body.Split('\n').First(l => l.StartsWith("data:"))[5..];
            return System.Text.Json.JsonDocument.Parse(json).RootElement;
        }

        System.Text.Json.JsonElement Call(System.Text.Json.JsonElement r)
        {
            Assert.True(r.TryGetProperty("result", out var result), r.ToString());
            return System.Text.Json.JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        }

        var tools = await Rpc("tools/list");
        Assert.True(tools.TryGetProperty("result", out _), tools.ToString());
        var names = tools.GetProperty("result").GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToHashSet();
        Assert.Superset(new HashSet<string?> { "list_tags", "create_tag", "publish", "update", "list", "get", "set", "delete", "share", "list_links", "revoke_link" }, names);

        Call(await Rpc("tools/call", new { name = "create_tag", arguments = new { name = "report", description = "Reports" } }));
        var published = Call(await Rpc("tools/call", new
        {
            name = "publish",
            arguments = new
            {
                files = new object[]
                {
                    new { path = "index.html", content = "<title>Agent page</title><h1>hi</h1>" },
                    new { path = "logo.png", content = Convert.ToBase64String([1, 2, 3]), encoding = "base64" },
                },
                tags = new[] { "report" },
            },
        }));
        Assert.Equal("Agent page", published.GetProperty("title").GetString());
        Assert.Equal("private", published.GetProperty("visibility").GetString());
        Assert.Equal("report", published.GetProperty("tags")[0].GetString());
        var slug = published.GetProperty("id").GetString();
        Assert.Equal(new byte[] { 1, 2, 3 }, await (await c.SendAsync(TestApp.Request(HttpMethod.Get, published.GetProperty("contentUrl").GetString() + "logo.png", t))).Content.ReadAsByteArrayAsync());

        var link = Call(await Rpc("tools/call", new { name = "share", arguments = new { id = slug, expires = "24h", password = "x" } }));
        Assert.Contains("/s/", link.GetProperty("url").GetString());
        Assert.True(link.GetProperty("password").GetBoolean());
        Assert.Equal(1, Call(await Rpc("tools/call", new { name = "list_links", arguments = new { id = slug } })).GetProperty("links").GetArrayLength());
        Call(await Rpc("tools/call", new { name = "revoke_link", arguments = new { id = slug, link = link.GetProperty("id").GetString() } }));

        var tagList = Call(await Rpc("tools/call", new { name = "list_tags" }));
        Assert.Equal(1, tagList.GetProperty("tags")[0].GetProperty("artifacts").GetInt32());

        // an error gives a message to the agent
        var error = await Rpc("tools/call", new { name = "get", arguments = new { id = "nothing" } });
        Assert.True(error.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("does not exist", error.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());

        // the sign-in cookie is not accepted, only a token
        var browser = app.Client();
        await TestApp.LoginAsync(browser, "alice");
        var cookieReq = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }) };
        cookieReq.Headers.Accept.ParseAdd("application/json");
        cookieReq.Headers.Accept.ParseAdd("text/event-stream");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync(cookieReq)).StatusCode);
        Assert.NotNull(slug);
    }

    [Fact]
    public async Task Quick_put_single_file_with_range()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var body = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4 0123456789"));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Put, "/api/v1/put/report%20Q4.pdf?visibility=public", t, body)), HttpStatusCode.Created);
        Assert.Equal("files", a.GetProperty("kind").GetString());
        Assert.Equal("report Q4.pdf", a.GetProperty("title").GetString());
        var fileUrl = a.GetProperty("fileUrl").GetString()!;
        Assert.EndsWith("/report%20Q4.pdf", fileUrl);

        // a PDF in the viewer has no sandbox (Chrome blocks it in a sandboxed iframe)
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

        // a/b.txt exists (a/index.html does not)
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
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=public&title=Photos", t,
            TestApp.Multipart(("a.txt", "a"), ("<b>.txt", "b")))), HttpStatusCode.Created);
        Assert.Equal("files", a.GetProperty("kind").GetString());
        var html = await (await c.GetAsync(a.GetProperty("contentUrl").GetString())).Content.ReadAsStringAsync();
        Assert.Contains("Photos", html);
        Assert.Contains("&lt;b&gt;.txt", html);
        Assert.DoesNotContain("<b>.txt", html);
    }

    [Fact]
    public async Task Path_mode_serves_under_c_with_sandbox()
    {
        await using var app = await TestApp.StartAsync(subdomain: false);
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=users", t, TestApp.Multipart(Site))), HttpStatusCode.Created);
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
        Assert.DoesNotContain("sandbox", css.Headers.GetValues("Content-Security-Policy").Single()); // only frame-ancestors
        var svg = await bob.GetAsync($"/c/{slug}/img/dot.svg");
        Assert.Contains("sandbox allow-scripts", svg.Headers.GetValues("Content-Security-Policy").Single());

        // the application continues to work next to the content
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync("/")).StatusCode);

        // access with a different server name: the links and redirects stay on that host
        var other = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Get, $"https://other-machine:8443/api/v1/artifacts/{slug}", t)), HttpStatusCode.OK);
        Assert.Equal($"https://other-machine:8443/c/{slug}/", other.GetProperty("artifact").GetProperty("contentUrl").GetString());
        Assert.Equal($"https://other-machine:8443/a/{slug}", other.GetProperty("artifact").GetProperty("manageUrl").GetString());
        var anonOther = await c.GetAsync($"https://other-machine:8443/c/{slug}/");
        Assert.StartsWith("https://other-machine:8443/auth/grant?", anonOther.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Path_mode_over_plain_http_on_other_host()
    {
        // APP_URL=http://localhost, but the user comes with the machine name and without HTTPS
        await using var app = await TestApp.StartAsync(subdomain: false, new() { ["DROP_APP_URL"] = "http://localhost:5000" });
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        c.BaseAddress = new Uri("http://david-homelab:32089");
        var a = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=users", t, TestApp.Multipart(Site))), HttpStatusCode.Created);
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

        // without the CSRF header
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

        // a token cannot create a different token
        var viaToken = TestApp.Request(HttpMethod.Post, "/api/v1/tokens", t, JsonContent.Create(new { name = "x" }));
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Client().SendAsync(viaToken)).StatusCode);

        // revoke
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
    public async Task Maintenance_purges_deleted_artifacts_and_unused_blobs()
    {
        await using var app = await TestApp.StartAsync();
        var (_, t) = await app.UserWithTokenAsync("alice");
        var c = app.Client();
        var keep = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t, TestApp.Multipart(("keep.txt", "keep")))), HttpStatusCode.Created);
        var gone = await TestApp.JsonAsync(await c.SendAsync(TestApp.Request(HttpMethod.Post, "/api/v1/artifacts", t, TestApp.Multipart(("gone.txt", "gone")))), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(TestApp.Request(HttpMethod.Delete, $"/api/v1/artifacts/{gone.GetProperty("id").GetString()}", t))).StatusCode);

        var store = app.Services.GetRequiredService<Data.Store>();
        var blobs = app.Services.GetRequiredService<Storage.BlobStore>();
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("gone")));
        var keepSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("keep")));
        await using (var conn = await store.OpenAsync())
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE artifacts SET deleted_at = 1 WHERE deleted_at IS NOT NULL";
            await cmd.ExecuteNonQueryAsync();
        }

        // the blob is new: the grace time keeps it; make it old
        File.SetLastWriteTimeUtc(blobs.PathFor(sha), DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(blobs.PathFor(keepSha), DateTime.UtcNow.AddDays(-1));

        var result = await app.Services.GetRequiredService<Storage.Maintenance>().RunAsync();
        Assert.Equal(1, result.PurgedArtifacts);
        Assert.Equal(1, result.DeletedBlobs);
        Assert.False(File.Exists(blobs.PathFor(sha)));
        Assert.True(File.Exists(blobs.PathFor(keepSha)));
        Assert.Null(await store.GetArtifactBySlugAsync(gone.GetProperty("id").GetString()!));
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(TestApp.Request(HttpMethod.Get, $"/api/v1/artifacts/{keep.GetProperty("id").GetString()}", t))).StatusCode);
    }

    [Fact]
    public async Task Web_pages_render()
    {
        await using var app = await TestApp.StartAsync();
        var c = app.Client();
        Assert.Contains("Sign in", await c.GetStringAsync("/"));
        await TestApp.LoginAsync(c, "dana", admin: true);
        var home = await c.GetStringAsync("/");
        Assert.Contains("My artifacts", home);
        Assert.Contains(">admin<", home);
        Assert.Contains("Access tokens", await c.GetStringAsync("/access/tokens"));
        Assert.Contains("/api/swagger/", await c.GetStringAsync("/access/api"));
        var spec = await c.GetStringAsync("/api/openapi.json");
        Assert.Contains("\"/api/v1/artifacts/{slug}\"", spec);
        Assert.Contains("Upload a new artifact", spec);
        Assert.Contains("bearer", spec);
        Assert.DoesNotContain("/healthz", spec);                          // only the REST API
        Assert.Contains("swagger-ui", await app.Client().GetStringAsync("/api/swagger/index.html"));
        Assert.Equal("/access/tokens", (await c.GetAsync("/tokens")).Headers.Location!.OriginalString);
        Assert.Contains("claude mcp add --transport http drop https://drop.test/mcp", await c.GetStringAsync("/access/mcp"));
        Assert.Contains("https://drop.test/cli/drop", await c.GetStringAsync("/access/cli"));
        var cli = await c.GetStringAsync("/cli/drop");
        Assert.StartsWith("#!/usr/bin/env bash", cli);
        Assert.Contains("${DROP_SERVER:-https://drop.test}", cli);
        Assert.Contains("New tag", await c.GetStringAsync("/tags"));
        Assert.Contains($"drop {AppInfo.Version}", home);                 // the footer with the version
        Assert.Contains("https://github.com/davidindra/drop", home);

        // the admin overview: only for admins
        var admin = await c.GetStringAsync("/admin");
        Assert.Contains("Disk usage", admin);
        var maint = new HttpRequestMessage(HttpMethod.Post, "/admin?handler=Maintenance")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = System.Text.RegularExpressions.Regex.Match(admin, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value,
            }),
        };
        var ran = await c.SendAsync(maint);
        Assert.Equal(HttpStatusCode.Redirect, ran.StatusCode);
        Assert.StartsWith("/admin?purged=0", ran.Headers.Location!.OriginalString);
        var user = app.Client();
        await TestApp.LoginAsync(user, "erin");
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync("/admin")).StatusCode);

        var csrf = await TestApp.CsrfAsync(c);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = TestApp.Multipart(Site) };
        req.Headers.Add("X-Drop-CSRF", csrf);
        var slug = (await TestApp.JsonAsync(await c.SendAsync(req), HttpStatusCode.Created)).GetProperty("id").GetString();
        var detail = await c.GetStringAsync($"/a/{slug}");
        Assert.Contains("img/dot.svg", detail);
        Assert.Contains("Upload a new version", detail);
        Assert.Contains("<iframe", detail);
        Assert.DoesNotContain("<details class=\"card\" open", detail); // site: the file list is collapsed

        // files (not a site): no preview, the file list is expanded
        var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/artifacts") { Content = TestApp.Multipart(("a.txt", "a"), ("b.txt", "b")) };
        req2.Headers.Add("X-Drop-CSRF", csrf);
        var filesSlug = (await TestApp.JsonAsync(await c.SendAsync(req2), HttpStatusCode.Created)).GetProperty("id").GetString();
        var filesDetail = await c.GetStringAsync($"/a/{filesSlug}");
        Assert.DoesNotContain("<iframe", filesDetail);
        Assert.Contains("<details class=\"card\" open", filesDetail);
    }

    [Fact]
    public async Task Czech_user_interface_from_accept_language_and_cookie()
    {
        await using var app = await TestApp.StartAsync();
        var cs = Localization.LoadCs();
        var c = app.Client();

        var req = new HttpRequestMessage(HttpMethod.Get, "/");
        req.Headers.AcceptLanguage.ParseAdd("cs-CZ,cs;q=0.9,en;q=0.8");
        var html = await (await c.SendAsync(req)).Content.ReadAsStringAsync();
        Assert.Contains("lang=\"cs\"", html);
        Assert.Contains(cs.Strings["Share files and sites"], html);

        // the language switch keeps the language in a cookie, also against Accept-Language
        var sw = await c.GetAsync("/lang/en?r=%2Ftokens");
        Assert.Equal("/tokens", sw.Headers.Location!.OriginalString);
        var again = new HttpRequestMessage(HttpMethod.Get, "/");
        again.Headers.AcceptLanguage.ParseAdd("cs");
        Assert.Contains("Share files and sites", await (await c.SendAsync(again)).Content.ReadAsStringAsync());
        Assert.Equal("/", (await c.GetAsync("/lang/cs?r=%2F%2Fevil.example")).Headers.Location!.OriginalString);

        // an API error in Czech
        var (_, token) = await app.UserWithTokenAsync("alice");
        var bad = TestApp.Request(HttpMethod.Post, "/api/v1/artifacts?visibility=nobody", token, TestApp.Multipart(("a.txt", "a")));
        bad.Headers.AcceptLanguage.ParseAdd("cs");
        var err = await TestApp.JsonAsync(await app.Client().SendAsync(bad), HttpStatusCode.BadRequest);
        Assert.Equal(cs.Strings["The visibility must be private, users or public."], err.GetProperty("error").GetString());
    }

    [Fact]
    public void Czech_translations_are_used_and_consistent()
    {
        var cs = Localization.LoadCs();
        var src = Path.Combine(Localization.RepoRoot(), "src", "Drop");
        var code = string.Concat(Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs") || f.EndsWith(".cshtml") || f.EndsWith(".js")) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText));

        static string Literal(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        static IEnumerable<string> Holes(string s) => System.Text.RegularExpressions.Regex.Matches(s, @"(?<!\{)\{\d\}").Select(m => m.Value).Order();

        foreach (var (en, translated) in cs.Strings)
        {
            Assert.True(code.Contains(en) || code.Contains(Literal(en)), $"cs.json: the key is not used in the code: {en}");
            Assert.Equal(Holes(en), Holes(translated));
        }

        foreach (var (en, forms) in cs.Plurals)
        {
            Assert.True(code.Contains(Literal(en)) || code.Contains(en), $"cs.json: the plural key is not used in the code: {en}");
            Assert.Equal(3, forms.Length);
        }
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
    public async Task One_local_user_signs_in_with_the_configured_password()
    {
        await using var app = await TestApp.StartAsync(extra: new()
        {
            ["DROP_DEV_AUTH"] = null, ["DROP_USER"] = "david", ["DROP_PASSWORD"] = "correct horse battery",
        });
        var c = app.Client();
        var page = await c.GetStringAsync("/login");
        Assert.Contains("type=\"password\"", page);
        var token = System.Text.RegularExpressions.Regex.Match(page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;

        HttpContent Form(string user, string password) => new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = user, ["password"] = password, ["__RequestVerificationToken"] = token, ["returnUrl"] = "/tokens",
        });

        var bad = await c.PostAsync("/login", Form("david", "wrong password"));
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        Assert.Contains("The user name or the password is not correct.", await bad.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/me")).StatusCode);

        var ok = await c.PostAsync("/login", Form("david", "correct horse battery"));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal("/tokens", ok.Headers.Location!.OriginalString);
        var me = await TestApp.JsonAsync(await c.GetAsync("/api/v1/me"), HttpStatusCode.OK);
        Assert.True(me.GetProperty("admin").GetBoolean());

        // the dev user selection does not work in this mode: the user stays david
        var anon = app.Client();
        var anonToken = System.Text.RegularExpressions.Regex.Match(await anon.GetStringAsync("/login"), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        await anon.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "mallory", ["__RequestVerificationToken"] = anonToken }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Sign_in_attempts_are_limited()
    {
        await using var app = await TestApp.StartAsync(extra: new()
        {
            ["DROP_DEV_AUTH"] = null, ["DROP_USER"] = "david", ["DROP_PASSWORD"] = "correct horse battery",
        });
        var c = app.Client();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
        {
            statuses.Add((await c.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "x" }))).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    [Theory]
    [InlineData("DROP_USER", "david")]
    [InlineData("DROP_PASSWORD", "long enough password")]
    public void Local_user_needs_name_and_password(string key, string value)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DROP_APP_URL"] = "https://x.test", [key] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => DropOptions.FromConfiguration(cfg));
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

/// <summary>Reads the Czech translation file of the application.</summary>
internal static class Localization
{
    public sealed record Catalog(Dictionary<string, string> Strings, Dictionary<string, string[]> Plurals);

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Drop.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    public static Catalog LoadCs() =>
        System.Text.Json.JsonSerializer.Deserialize<Catalog>(
            File.ReadAllText(Path.Combine(RepoRoot(), "src", "Drop", "Localization", "cs.json")),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
}
