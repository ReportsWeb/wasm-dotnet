using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.FileProviders;
using Pao.Reports.Web;

JsonObject CreatePrintData(string definitionPath)
{
    var definition = JsonNode.Parse(File.ReadAllText(definitionPath))!.AsObject();
    var report = new PrintData().SetDefinition(definition).PageStart()
        .SetValue("Title", "C#/.NETから、あっという間に帳票出力")
        .SetValue("CustomerName", "株式会社パオ").PageEnd();
    return JsonNode.Parse(report.ToJson())!.AsObject();
}

var builder = WebApplication.CreateBuilder(args);
var sampleDir = builder.Environment.ContentRootPath;
// Docker の中では 8080 番。外（dotnet run）では 127.0.0.1 の 19230 番（compose と同じ番号）。
var port = Environment.GetEnvironmentVariable("PORT") ?? (LocalRun.InDocker ? "8080" : "19230");
builder.WebHost.UseUrls(LocalRun.InDocker ? $"http://0.0.0.0:{port}" : $"http://127.0.0.1:{port}");
// 印刷データは64MiBまで受け付ける（既定の約28.6MiBのままだと大きな帳票が500になった）。
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
builder.Services.AddHttpClient("engine", c => c.Timeout = TimeSpan.FromSeconds(90));
var reportsWeb = LocalRun.FindReportsWeb(sampleDir);
if (reportsWeb is null)
{
    Console.WriteLine("Runtime/reports.web が見つかりません。ZIP を展開したフォルダーの並びのまま動かしてください。");
    return 1;
}
var engine = await LocalRun.PrepareEngineAsync(reportsWeb);
var app = builder.Build();
app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(reportsWeb), RequestPath = "/reports.web" });
app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(reportsWeb), RequestPath = "/demo/reports.web" });
app.MapGet("/", () => Results.File(Path.Combine(sampleDir, "index.html"), "text/html; charset=utf-8"));
app.MapGet("/print-data", () => Results.Json(CreatePrintData(Path.Combine(sampleDir, "definition", "quick-report.prepdj"))));
app.MapPost("/pdf", async (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    using var client = new ReportsWebEngine(engine);
    return Results.File(await client.RenderPdfAsync(await reader.ReadToEndAsync()), "application/pdf");
});
app.Lifetime.ApplicationStarted.Register(() => LocalRun.Announce($"http://127.0.0.1:{port}/"));
app.Lifetime.ApplicationStopping.Register(LocalRun.StopEngine);
app.Run();
return 0;

// Docker を使わずに `dotnet run` だけで動かすための準備（Docker の中では何もしない）。
// - 製品（Runtime/reports.web）は、ZIP の並びのまま ../../../Runtime/reports.web にある。
// - PDF を作るエンジンは、REPORTS_ENGINE_URL が無ければ 127.0.0.1:3107。居なければ、PC の Node.js で子として起動する。
static class LocalRun
{
    public static readonly bool InDocker = File.Exists("/app/reports.web/design/index.html");
    static Process? engineProcess;

    public static string? FindReportsWeb(string sampleDir)
    {
        var configured = Environment.GetEnvironmentVariable("REPORTS_WEB_ROOT");
        if (!string.IsNullOrEmpty(configured)) return Path.GetFullPath(configured);
        if (InDocker) return "/app/reports.web";
        for (var dir = new DirectoryInfo(sampleDir); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Runtime", "reports.web");
            if (File.Exists(Path.Combine(candidate, "design", "index.html"))) return candidate;
        }
        return null;
    }

    static async Task<bool> AliveAsync(string url)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
            return (await http.GetAsync(url + "/health")).IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    static string? FindNode()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe" } : new[] { "node" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var name in names)
            {
                try { var path = Path.Combine(dir.Trim('"'), name); if (File.Exists(path)) return path; }
                catch (ArgumentException) { }
            }
        return null;
    }

    public static async Task<string> PrepareEngineAsync(string reportsWeb)
    {
        var configured = Environment.GetEnvironmentVariable("REPORTS_ENGINE_URL");
        if (!string.IsNullOrEmpty(configured)) return configured.TrimEnd('/');
        if (InDocker) return "http://engine:3107";
        const string url = "http://127.0.0.1:3107";
        if (await AliveAsync(url)) return url;
        var server = Path.Combine(reportsWeb, "server", "server.mjs");
        var node = FindNode();
        if (node is null)
        {
            Console.WriteLine("PDF の保存には Node.js か Docker が要ります（https://nodejs.org/）。プレビューはこのまま使えます。");
            return url;
        }
        var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--max-old-space-size=1024");
        start.ArgumentList.Add(server);
        start.Environment["REPORTS_ENGINE_ROOT"] = Path.GetDirectoryName(server)!;
        start.Environment["REPORTS_ENGINE_PORT"] = "3107";
        start.Environment["REPORTS_ENGINE_HOST"] = "127.0.0.1";
        engineProcess = Process.Start(start);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => StopEngine();
        for (var i = 0; i < 60 && engineProcess is { HasExited: false }; i++)
        {
            if (await AliveAsync(url)) return url;
            await Task.Delay(500);
        }
        Console.WriteLine("PDF 用のエンジンを起動できませんでした（3107 番が使用中かもしれません）。プレビューはこのまま使えます。");
        return url;
    }

    public static void StopEngine()
    {
        try { if (engineProcess is { HasExited: false }) engineProcess.Kill(); } catch (InvalidOperationException) { }
    }

    // 端末から起動したときだけ、ブラウザーで開く（REPORTS_NO_BROWSER=1 で止められる）。
    public static void Announce(string url)
    {
        if (InDocker) return;
        Console.WriteLine($"見本の帳票：{url}（止めるときは Ctrl+C）");
        if (Console.IsOutputRedirected || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REPORTS_NO_BROWSER"))) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
    }
}
