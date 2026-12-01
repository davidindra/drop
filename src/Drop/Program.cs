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

// `dotnet Drop.dll backup <file>` and `dotnet Drop.dll restore <file> [--force]`: see the README (Backup).
// They use only DROP_DATA, thus they do not need the other settings.
try
{
    if (args is ["backup", var target])
    {
        var r = await Drop.Storage.Backup.CreateAsync(DataDir(), target);
        Console.WriteLine($"Backup {r.Path}: {r.Bytes} bytes, {r.Blobs} blobs.");
        return 0;
    }

    if (args is ["restore", var archive, ..] && args.Skip(2).All(a => a == "--force"))
    {
        var n = await Drop.Storage.Backup.RestoreAsync(archive, DataDir(), force: args.Length > 2);
        Console.WriteLine($"Restored {n} files into {DataDir()}. Start drop now.");
        return 0;
    }
}
catch (Exception e) when (e is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
{
    // A message is sufficient for the operator; a stack trace does not help.
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}

if (args is ["backup", ..] or ["restore", ..])
{
    Console.Error.WriteLine("Usage: dotnet Drop.dll backup <file.tar.gz> | restore <file.tar.gz> [--force]");
    return 2;
}

var app = Drop.DropApp.Build(args);
await app.RunAsync();
return 0;

static string DataDir() => Path.GetFullPath(Environment.GetEnvironmentVariable("DROP_DATA") is { Length: > 0 } d ? d : "data");

public partial class Program;
