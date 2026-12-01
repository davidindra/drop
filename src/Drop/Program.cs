// `dotnet Drop.dll healthcheck`: the check for the Docker HEALTHCHECK (the image has no curl).
if (args is ["healthcheck", ..])
{
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';')[0] ?? "8080";
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    try
    {
        var res = await http.GetAsync($"http://127.0.0.1:{port}/healthz");
        return res.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        return 1;
    }
}

var app = Drop.DropApp.Build(args);
await app.RunAsync();
return 0;

public partial class Program;
