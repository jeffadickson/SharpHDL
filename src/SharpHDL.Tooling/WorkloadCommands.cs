using System.Globalization;

namespace SharpHDL.Tooling;

/// <summary>Run an existing demo, benchmark or Linux fuzz launcher in a trusted
/// SharpHDL checkout. EvidenceDirectory must be fresh. OutputDirectory is
/// required for generators. Fuzz budgets are in seconds. On Windows,
/// UseWsl explicitly permits running the Linux-only AFL++ engine in WSL.</summary>
public sealed record WorkloadRequest(string Workspace, string EvidenceDirectory,
    string? OutputDirectory = null, int TimeoutMilliseconds = 600000,
    int Seconds = 60, int Cycles = 200000, int Trials = 3, string? Rom = null,
    bool UseWsl = false);

/// <summary>Fixed workload adapters. No shell command strings or interactive
/// BenchmarkDotNet selection. Native AOT is never requested.</summary>
public static class WorkloadCommands
{
    private sealed record Spec(string Id, string Project, string? Mode = null);
    private static readonly Spec[] Inventory =
    [
        new("demo.z80","Z80Demo"), new("demo.core","CoreHlsDemo"), new("demo.cil","CilCoreDemo"),
        new("demo.axi","AxiFirRtlDemo"), new("demo.axi_suite","AxiFirRtlDemo","--suite"),
        new("demo.axi_table","AxiFirRtlDemo","--table"), new("demo.axi_scheduled","AxiFirRtlDemo","--scheduled"),
        new("demo.axi_ram","AxiFirRtlDemo","--ram"), new("demo.axi_atomic","AxiFirRtlDemo","--atomic"),
        new("bench.multiplier","MultiplierBench"), new("bench.simulator","SimulatorBench"),
        new("bench.conformance","SimulatorBench","--conformance"), new("bench.tinyrisc","SimulatorBench","--tinyrisc"),
        new("bench.scheduled","ScheduledBench","*ScheduledSimulationBenchmarks*"),
        new("bench.observation","ScheduledBench","*ObservedSimulationBenchmarks*"),
        new("demo.native_tinyrisc","NativeTinyRisc"),
        new("fuzz.documentation","documentation"),new("fuzz.scheduled","scheduled"),new("fuzz.z80","z80")
    ];

    /// <summary>Stable names shared by ToolCli and MCP.</summary>
    public static IReadOnlyList<RegisteredCommand<WorkloadRequest,ToolCommandResult>> All { get; } =
        Array.AsReadOnly(Inventory.Select(s=>new RegisteredCommand<WorkloadRequest,ToolCommandResult>(
            new("sharphdl."+s.Id,"sharphdl_"+s.Id.Replace('.','_'),
                $"Run {s.Id} in a trusted checkout. Creates build outputs and retained evidence. No undo."),
            (request,token)=>Run(s,request,token))).ToArray());

    private static async Task<ToolCommandResult> Run(Spec spec,WorkloadRequest? request,CancellationToken token)
    {
        string id="sharphdl."+spec.Id;
        ToolCommandResult Invalid(string reason)=>new(id,ToolCommandStatus.InvalidInput,2,reason);
        if(token.IsCancellationRequested)return new(id,ToolCommandStatus.Cancelled,130,"Cancelled before launch.");
        if(request==null || !Directory.Exists(request.Workspace) || string.IsNullOrWhiteSpace(request.EvidenceDirectory))
            return Invalid("Supply a checkout and a fresh evidence path.");
        string root=Path.GetFullPath(request.Workspace);
        string Number(int x)=>x.ToString(CultureInfo.InvariantCulture);
        string executable="dotnet";
        var args=new List<string>();
        if(spec.Id.StartsWith("fuzz.",StringComparison.Ordinal))
        {
            var script=Path.Combine(root,"tools","run-"+spec.Project+"-fuzz.sh");
            if(!File.Exists(script)||request.Seconds is <1 or >3600)
                return Invalid("Require the fuzz launcher and 1..3600 seconds.");
            if(OperatingSystem.IsWindows() && request.UseWsl)
            {
                if(!File.Exists(Path.Combine(root,"tools","run-wsl-fuzz.sh")))
                    return Invalid("Missing WSL campaign adapter.");
                executable="wsl.exe";
                args.AddRange(["--cd",root,"--exec","bash","tools/run-wsl-fuzz.sh",spec.Project,Number(request.Seconds)]);
            }
            else if(OperatingSystem.IsLinux())
            {
                executable="bash";
                args.AddRange([script,Number(request.Seconds)]);
            }
            else return Invalid("Use Linux or opt into UseWsl on Windows for AFL++.");
        }
        else
        {
            var project=Path.Combine(root,"tools","SharpHDL."+spec.Project,"SharpHDL."+spec.Project+".csproj");
            if(!File.Exists(project))return Invalid("Missing workload project "+project);
            if(request.EvidenceDirectory.Contains('\0'))return Invalid("Invalid evidence path.");
            args.AddRange(["run","--project",project,"-c","Release","--artifacts-path",
                Path.Combine(Path.GetFullPath(request.EvidenceDirectory),"managed"),"--"]);
            switch(spec.Id)
            {
                case "bench.simulator":
                    if(request.Cycles is <1 or >10000000)return Invalid("Cycles must be in 1..10000000.");
                    args.Add(Number(request.Cycles));
                    break;
                case "bench.scheduled":
                case "bench.observation":
                    if(spec.Id=="bench.observation")args.Add("--qualified-baseline");
                    args.AddRange(["--filter",spec.Mode!,"--artifacts",Path.Combine(Path.GetFullPath(request.EvidenceDirectory),"benchmarks")]);
                    break;
                case "demo.native_tinyrisc":
                    if(!File.Exists(Path.Combine(root,"generated/tinyrisc/hello_world.hex")))
                        return Invalid("Generate the HelloWorld ROM in the checkout first.");
                    args.Add(root);
                    break;
                default:
                    if(!Directory.Exists(request.OutputDirectory))return Invalid("Select an existing output directory.");
                    if(spec.Mode!=null)args.Add(spec.Mode);
                    if(spec.Id=="bench.tinyrisc")
                    {
                        if(!File.Exists(request.Rom)||request.Trials is <3 or >15||request.Cycles is <1 or >10000000)
                            return Invalid("Require a ROM file, 3..15 trials and 1..10000000 cycles.");
                        args.AddRange([Path.GetFullPath(request.Rom),Number(request.Cycles),Number(request.Trials)]);
                    }
                    args.Add(Path.GetFullPath(request.OutputDirectory));
                    break;
            }
        }
        var result=await ToolCommandRegistry.Command.InvokeAsync(
            new(executable,args.ToArray(),root,request.EvidenceDirectory,request.TimeoutMilliseconds),token);
        return result with { Operation=id };
    }
}
