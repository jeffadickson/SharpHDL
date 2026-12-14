using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using SharpHDL.Live;

string? listenUrl = null;
string initialTarget = "pipeline";
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int port))
    {
        listenUrl = $"http://127.0.0.1:{port}";
        i++;
    }
    else if (args[i] == "--urls" && i + 1 < args.Length)
    {
        listenUrl = args[i + 1];
        i++;
    }
    else if (args[i] == "--target" && i + 1 < args.Length)
    {
        initialTarget = args[i + 1];
        i++;
    }
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(listenUrl ?? "http://127.0.0.1:8093");
var app = builder.Build();

static string? FindPipelineDocsRoot(string? startDir)
{
    if (string.IsNullOrWhiteSpace(startDir)) return null;
    var cur = new DirectoryInfo(startDir);
    while (cur is not null)
    {
        string candidate = Path.Combine(cur.FullName, "docs", "pipeline");
        if (Directory.Exists(candidate)) return candidate;
        cur = cur.Parent;
    }
    return null;
}

string? docsRoot = FindPipelineDocsRoot(app.Environment.ContentRootPath)
                ?? FindPipelineDocsRoot(Directory.GetCurrentDirectory())
                ?? FindPipelineDocsRoot(AppContext.BaseDirectory);

if (docsRoot is not null)
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(docsRoot) });

var commands = new DebugCommands(new UnifiedDebugService(initialTarget));

static IResult ToHttpResult(DebugOperationResult res, string? contentType = null) =>
    res.Success ? (contentType is null ? Results.Json(res.Payload) : Results.Text((string)res.Payload!, contentType))
    : res.StatusCode == 409 ? Results.Conflict(res.Error)
    : Results.BadRequest(res.Error);

app.MapGet("/api/targets", () => ToHttpResult(commands.Execute("targets", new())));
app.MapPost("/api/target", (UnifiedTargetRequest req) => ToHttpResult(commands.Execute("target", new(Target: req.Target, Backend: req.Backend))));

app.MapGet("/api/state", () => ToHttpResult(commands.Execute("state", new())));
app.MapPost("/api/reset", () => ToHttpResult(commands.Execute("reset", new())));
app.MapPost("/api/step", (UnifiedStepRequest cmd) => ToHttpResult(commands.Execute("step", new(Step: cmd))));
app.MapPost("/api/stepBack", () => ToHttpResult(commands.Execute("stepBack", new())));
app.MapPost("/api/run", (int? maxCycles) => ToHttpResult(commands.Execute("run", new(MaxCycles: maxCycles ?? 5000))));

app.MapPost("/api/watches", (UnifiedWatchRequest req) => ToHttpResult(commands.Execute("watch", new(Name: req.Name))));
app.MapDelete("/api/watches/{name}", (string name) => ToHttpResult(commands.Execute("unwatch", new(Name: name))));

app.MapPost("/api/breakpoints", (UnifiedBreakpointRequest req) => ToHttpResult(commands.Execute("break", new(Breakpoint: req))));
app.MapDelete("/api/breakpoints", () => ToHttpResult(commands.Execute("clear", new())));

app.MapGet("/api/memory", (string? name, int? offset, int? count) =>
    ToHttpResult(commands.Execute("read", new(Name: name, Offset: offset ?? 0, Count: count ?? 32))));
app.MapPost("/api/memory", (UnifiedMemoryWriteRequest req) => ToHttpResult(commands.Execute("write", new(Write: req))));

app.MapGet("/api/vcd", () => ToHttpResult(commands.Execute("vcd", new()), "text/plain"));
app.MapGet("/api/snapshot", () => ToHttpResult(commands.Execute("snapshot", new()), "application/json"));
app.MapPost("/api/snapshot", async (HttpRequest req) =>
{
    using var reader = new StreamReader(req.Body);
    string body = await reader.ReadToEndAsync();
    return ToHttpResult(commands.Execute("restore", new(Snapshot: body)));
});

app.MapGet("/api/schematic", () => ToHttpResult(commands.Execute("schematic", new()), "image/svg+xml"));
app.MapGet("/api/hierarchy", () => ToHttpResult(commands.Execute("hierarchy", new())));
app.MapGet("/api/pipeline-trace", () => ToHttpResult(commands.Execute("trace", new()), "application/json"));

if (docsRoot is not null)
    app.MapGet("/", () => Results.Redirect("/index.html"));

app.Run();
