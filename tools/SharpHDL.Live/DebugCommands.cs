using SharpHDL.Tooling;
using static SharpHDL.Live.DebugOperationResult;

namespace SharpHDL.Live;

/// <summary>Typed parameters for a debugger operation on the current server session.</summary>
public sealed record DebugRequest(string? Target = null, string? Backend = null,
    UnifiedStepRequest? Step = null, int MaxCycles = 5000, string? Name = null,
    UnifiedBreakpointRequest? Breakpoint = null, int Offset = 0, int Count = 32,
    UnifiedMemoryWriteRequest? Write = null, string? Snapshot = null);

/// <summary>One registry per server. Operations use the service's synchronized state.</summary>
public sealed class DebugCommands(UnifiedDebugService service)
{
    /// <summary>Dispatch a validated request without opening an interactive prompt.</summary>
    public DebugOperationResult Execute(string operation, DebugRequest r)
    {
        if (r is null) return BadRequest("Request required.");
        return operation switch
        {
            "target" when string.IsNullOrWhiteSpace(r.Target) => BadRequest("Target required."),
            "watch" or "unwatch" when string.IsNullOrWhiteSpace(r.Name) => BadRequest("Name required."),
            "break" when string.IsNullOrWhiteSpace(r.Breakpoint?.Kind) => BadRequest("Breakpoint kind required."),
            "write" when r.Write is null => BadRequest("Write required."),
            "step" when r.Step is null => BadRequest("Step required."),
            "restore" when string.IsNullOrWhiteSpace(r.Snapshot) => BadRequest("Snapshot required."),
            "targets" => Ok(service.ListTargets()),
            "target" => service.SelectTarget(r.Target!, r.Backend),
            "state" => Ok(service.GetState()),
            "reset" => Ok(service.Reset()),
            "step" => service.Step(r.Step!),
            "stepBack" => service.StepBack(),
            "run" => service.Run(r.MaxCycles),
            "watch" => service.AddWatch(r.Name!),
            "unwatch" => service.RemoveWatch(r.Name!),
            "break" => service.AddBreakpoint(r.Breakpoint!),
            "clear" => service.ClearBreakpoints(),
            "read" => service.ReadMemory(r.Name, r.Offset, r.Count),
            "write" => service.WriteMemory(r.Write!),
            "vcd" => Ok(service.ExportVcd()),
            "snapshot" => Ok(service.ExportSnapshotJson()),
            "restore" => service.ImportSnapshotJson(r.Snapshot!),
            "schematic" => Ok(service.ExportSchematicSvg()),
            "hierarchy" => Ok(service.GetHierarchy()),
            "trace" => Ok(service.ExportPipelineTraceJson()),
            _ => BadRequest("Unknown debugger operation.")
        };
    }

    /// <summary>Stable tools bound to this session only. Mutations take effect on invocation.</summary>
    public IEnumerable<RegisteredCommand<DebugRequest, DebugOperationResult>> Registrations()
    {
        string[] names = ["targets", "target", "state", "reset", "step", "stepBack", "run", "watch", "unwatch", "break", "clear", "read", "write", "vcd", "snapshot", "restore", "schematic", "hierarchy", "trace"];
        foreach (string name in names)
            yield return new(new("sharphdl.debug." + name, "sharphdl_debug_" + name,
                "Debugger " + name + " on the current server session."), (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Execute(name, request));
            });
    }
}
