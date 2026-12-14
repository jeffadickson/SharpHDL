using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SharpHDL.Tooling;

/// <summary>Explicit editor selection and optional DAP arguments. A project
/// selector is resolved against the open workspace at execution time.</summary>
public sealed record EditorRequest(string? WorkspaceUri = null, string? ProjectId = null,
    string? File = null, string? Waveform = null, JsonElement? Arguments = null);

/// <summary>Editor outcome. A cancelled connection cannot roll back an operation
/// already dispatched to the editor.</summary>
public sealed record EditorOutcome(string Status, string? Diagnostic = null, JsonElement? Body = null);

/// <summary>Only the extension that started this server supplies its private
/// pipe endpoint. Clients cannot select an arbitrary destination or VS Code verb.</summary>
public static class EditorCommands
{
    private static readonly string[] Editor = "buildDesign runDesign verilatorLint verifyTinyRisc setupTools refreshVerification refreshProjects openVerificationFile jumpToMapped showMappedSignals openWaveforms generateProvenance addHardwareBreakpoint clearHardwareBreakpoints".Split(' ');
    private static readonly string[] Debug = "initialize launch configurationDone threads stackTrace scopes variables evaluate next stepIn stepOut stepBack continue pause setBreakpoints disconnect".Split(' ');

    /// <summary>Local editor and debug adapter registrations for the stdio server.</summary>
    public static IReadOnlyList<RegisteredCommand<EditorRequest,EditorOutcome>> All { get; } =
        Array.AsReadOnly(Editor.Select(name=>"editor."+name).Concat(Debug.Select(name=>"dap."+name))
            .Select(id=>new RegisteredCommand<EditorRequest,EditorOutcome>(
                new("sharphdl."+id,"sharphdl_"+id.Replace('.','_'),
                    "Invoke "+id+" in the connected SharpHDL extension. No automatic undo."),
                (request,token)=>Invoke(id,request,token))).ToArray());

    private static async Task<EditorOutcome> Invoke(string id,EditorRequest? request,CancellationToken token)
    {
        if(request==null || request.Arguments is { ValueKind: not JsonValueKind.Object })
            return new("InvalidInput","Supply a request with optional object arguments.");
        string? endpoint=Environment.GetEnvironmentVariable("SHARPHDL_EDITOR_PIPE");
        if(string.IsNullOrWhiteSpace(endpoint))return new("Unavailable","Launch MCP through the SharpHDL editor provider.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            using var pipe=new NamedPipeClientStream(".",endpoint,PipeDirection.InOut,PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000,deadline.Token);
            var frame=JsonSerializer.SerializeToUtf8Bytes(new {id,request},JsonSerializerOptions.Web);
            if(frame.Length>1048576)return new("InvalidInput","Editor request exceeds 1 MiB.");
            await pipe.WriteAsync(frame,deadline.Token);
            await pipe.WriteAsync(new byte[]{10},deadline.Token);
            using var reader=new StreamReader(pipe,Encoding.UTF8);
            var line=await reader.ReadLineAsync(deadline.Token);
            if(line==null)return new("Failed","Editor disconnected before replying.");
            return JsonSerializer.Deserialize<EditorOutcome>(line,JsonSerializerOptions.Web)
                ?? new("Failed","Empty editor outcome.");
        }
        catch(OperationCanceledException) { return new(token.IsCancellationRequested?"Cancelled":"TimedOut","Editor wait interrupted."); }
        catch(Exception ex) when(ex is IOException or TimeoutException or UnauthorizedAccessException or JsonException)
        { return new("Failed",ex.Message); }
    }
}
