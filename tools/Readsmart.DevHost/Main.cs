using System.Runtime.CompilerServices;
using Readsmart.Fakes;

// Runs the real app against a fake authentik and a fake Readwise, on this machine only.
//
//   dotnet run --project tools/Readsmart.DevHost
//
// Open http://localhost:5080, pick someone to be, and save the token "demo".

namespace Readsmart.DevHost;

public static class DevHost
{
    public static async Task Main(string[] args)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "../.."));
        await using var fakes = await FakeServices.StartAsync(5081);
        fakes.Readwise.PageSize = 100;
        fakes.Readwise.Libraries["demo"] = Sample.Library();
        fakes.Readwise.Libraries["demo2"] = new FakeLibrary();

        var data = Path.Combine(root, "data", "dev");
        Directory.CreateDirectory(data);
        var settings = fakes.Settings("http://localhost:5080", data);
        settings["Readsmart:Embedding:ModelDir"] = Path.Combine(root, "models/bge-small-en-v1.5");

        Console.WriteLine($"""
            Pages:  http://localhost:5080  (Readwise token: demo)
            MCP:    http://localhost:5080/mcp
            Token:  {fakes.Authentik.Token(lifetime: TimeSpan.FromHours(8))}
            """);

        // The shipped entry point, with nothing swapped out but its settings.
        var app = typeof(Program).Assembly.EntryPoint!;
        app.Invoke(null, [settings.Select(s => $"--{s.Key}={s.Value}")
            .Concat(["--applicationName=Readsmart", $"--contentRoot={Path.Combine(root, "src/Readsmart")}", "--urls=http://localhost:5080", .. args]).ToArray()]);
    }

    private static string Here([CallerFilePath] string path = "") => path;
}
