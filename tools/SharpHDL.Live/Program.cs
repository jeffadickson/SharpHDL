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

var service = new UnifiedDebugService(initialTarget);

static IResult ToHttpResult(DebugOperationResult res) =>
    res.Success ? Results.Json(res.Payload)
    : res.StatusCode == 409 ? Results.Conflict(res.Error)
    : Results.BadRequest(res.Error);

app.MapGet("/api/targets", () => Results.Json(service.ListTargets()));
app.MapPost("/api/target", (UnifiedTargetRequest req) => ToHttpResult(service.SelectTarget(req.Target, req.Backend)));

app.MapGet("/api/state", () => Results.Json(service.GetState()));
app.MapPost("/api/reset", () => Results.Json(service.Reset()));
app.MapPost("/api/step", (UnifiedStepRequest cmd) => ToHttpResult(service.Step(cmd)));
app.MapPost("/api/stepBack", () => ToHttpResult(service.StepBack()));
app.MapPost("/api/run", (int? maxCycles) => ToHttpResult(service.Run(maxCycles ?? 5000)));

app.MapPost("/api/watches", (UnifiedWatchRequest req) => ToHttpResult(service.AddWatch(req.Name)));
app.MapDelete("/api/watches/{name}", (string name) => ToHttpResult(service.RemoveWatch(name)));

app.MapPost("/api/breakpoints", (UnifiedBreakpointRequest req) => ToHttpResult(service.AddBreakpoint(req)));
app.MapDelete("/api/breakpoints", () => ToHttpResult(service.ClearBreakpoints()));

app.MapGet("/api/memory", (string? name, int? offset, int? count) =>
    ToHttpResult(service.ReadMemory(name, offset ?? 0, count ?? 32)));
app.MapPost("/api/memory", (UnifiedMemoryWriteRequest req) => ToHttpResult(service.WriteMemory(req)));

app.MapGet("/api/vcd", () => Results.Text(service.ExportVcd(), "text/plain"));
app.MapGet("/api/snapshot", () => Results.Text(service.ExportSnapshotJson(), "application/json"));
app.MapPost("/api/snapshot", async (HttpRequest req) =>
{
    using var reader = new StreamReader(req.Body);
    string body = await reader.ReadToEndAsync();
    return ToHttpResult(service.ImportSnapshotJson(body));
});

app.MapGet("/api/schematic", () => Results.Text(service.ExportSchematicSvg(), "image/svg+xml"));
app.MapGet("/api/hierarchy", () => Results.Json(service.GetHierarchy()));
app.MapGet("/api/pipeline-trace", () => Results.Text(service.ExportPipelineTraceJson(), "application/json"));

if (docsRoot is not null)
    app.MapGet("/", () => Results.Redirect("/index.html"));

app.Run();
