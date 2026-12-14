using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SharpHDL.Tooling;
using SharpHDL.Documentation;
using SharpHDL.Qualification;
using Xunit;

namespace SharpHDL.CommandTests;

public sealed class McpCommandTests
{
    private static string Dotnet => HdlToolRunner.FindExecutable("dotnet")!;
    private static string AssemblyPath(string name) => Path.Combine(AppContext.BaseDirectory, name + ".dll");
    private static string RuntimePath(string name) => Path.Combine(AppContext.BaseDirectory, name + ".runtimeconfig.json");
    private static string Root => Environment.GetEnvironmentVariable("CODEX_ARTIFACT_ROOT") ?? Path.GetTempPath();
    private static string NewEvidence() => Path.Combine(Root, "sharphdl-mcp-" + Guid.NewGuid().ToString("N"));

    private static Task<McpClient> ConnectAsync() =>
        McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "SharpHDL integration",
            Command = Dotnet,
            Arguments = ["exec", "--runtimeconfig", RuntimePath("SharpHDL.Mcp"), AssemblyPath("SharpHDL.Mcp")]
        }));

    private static Dictionary<string, object?> Input(string mode, string evidence, params string[] values) => new()
    {
        ["request"] = new ToolRunRequest(Dotnet,
            ["exec", "--runtimeconfig", RuntimePath("SharpHDL.ToolFixture"), AssemblyPath("SharpHDL.ToolFixture"), mode, ..values],
            AppContext.BaseDirectory, evidence, 15000)
    };

    private static JsonElement Outcome(CallToolResult result)
    {
        Assert.NotNull(result.StructuredContent);
        return JsonSerializer.SerializeToElement(result.StructuredContent);
    }

    [Fact]
    public async Task Design_and_debug_tools_share_state_and_recover_from_invalid_requests()
    {
        await using var client = await ConnectAsync();
        async Task<CallToolResult> Invoke(string name, object request) =>
            await client.CallToolAsync("sharphdl_" + name, new Dictionary<string, object?> { ["request"] = request });
        Assert.True((await Invoke("design_debug_tui", new { })).IsError);
        var workspace = NewEvidence();
        Assert.True((await Invoke("provenance_generate", new { workspace })).IsError);
        Assert.False(Directory.Exists(workspace));
        Directory.CreateDirectory(workspace);
        var generated = await Invoke("provenance_generate", new { workspace });
        Assert.False(generated.IsError, JsonSerializer.Serialize(generated.Content));
        var path = Path.Combine(workspace, "generated/vscode/ScheduledPolynomial1.v");
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(path + ".source-map.json"));
        Assert.Contains("debug-tui", Outcome(await Invoke("design_list", new { })).GetProperty("output").GetString());
        Assert.True((await Invoke("debug_step", new { step = new { steps = -1 } })).IsError);
        Assert.True(Outcome(await Invoke("debug_step", new { step = new { steps = 1 } })).GetProperty("success").GetBoolean());
        Assert.True(Outcome(await Invoke("debug_stepBack", new { })).GetProperty("success").GetBoolean());
    }

    [Theory]
    [InlineData("sharphdl_documentation_build")]
    [InlineData("sharphdl_equivalence_qualify")]
    [InlineData("sharphdl_formal_veloformal")]
    public async Task Campaign_tools_reject_missing_input_without_breaking_the_session(string tool)
    {
        await using var client = await ConnectAsync();
        var response = await client.CallToolAsync(tool,
            new Dictionary<string, object?> { ["request"] = null });
        Assert.True(response.IsError);
        var result = Outcome(response);
        Assert.Equal("InvalidInput", result.GetProperty("status").GetString());
        Assert.Equal("validate", result.GetProperty("stage").GetString());
        Assert.Equal(87, (await client.ListToolsAsync()).Count);
    }

    [Theory]
    [InlineData("sharphdl_rtl_ice40_build")]
    [InlineData("sharphdl_rtl_gowin_build")]
    [InlineData("sharphdl_sim_verilator")]
    [InlineData("sharphdl_certify_equiv")]
    [InlineData("sharphdl_timing_attribute")]
    [InlineData("sharphdl_formal_counterexample")]
    public async Task Fpga_build_tools_reject_missing_input_without_breaking_the_session(string tool)
    {
        await using var client = await ConnectAsync();
        var response = await client.CallToolAsync(tool,
            new Dictionary<string, object?> { ["request"] = null });
        Assert.True(response.IsError);
        var result = Outcome(response);
        Assert.Equal("InvalidInput", result.GetProperty("campaign").GetProperty("status").GetString());
        Assert.Equal(87, (await client.ListToolsAsync()).Count);
    }

    [Fact]
    public async Task Documentation_missing_dependency_does_not_claim_output()
    {
        await using var client = await ConnectAsync();
        string output = NewEvidence();
        string absent = "SharpHDL_missing_python_" + Guid.NewGuid().ToString("N");
        var response = await client.CallToolAsync("sharphdl_documentation_build",
            new Dictionary<string, object?>
            {
                ["request"] = new DocumentationRequest(AppContext.BaseDirectory, output, absent, absent)
            });
        Assert.True(response.IsError);
        Assert.Equal("MissingDependency", Outcome(response).GetProperty("status").GetString());
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task Qualification_tool_retains_real_solver_results_and_completion()
    {
        await using var client = await ConnectAsync();
        string output = NewEvidence();
        var response = await client.CallToolAsync("sharphdl_equivalence_qualify",
            new Dictionary<string, object?> { ["request"] = new EquivalenceRequest(output, SolverOnly: true) });
        var result = Outcome(response);
        Assert.False(response.IsError, result.GetRawText());
        Assert.Equal("Success", result.GetProperty("status").GetString());
        Assert.True(File.Exists(Path.Combine(output, "campaign-complete.json")));
        Assert.Equal(44, Directory.GetFiles(output, "solver.json", SearchOption.AllDirectories).Length);
        Assert.False(File.Exists(Path.Combine(output, "campaign-failure.json")));
    }

    [Fact]
    public async Task Discovery_matches_registry_and_invocation_preserves_process_failures()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync();
        var expected = new[] { ToolCommandRegistry.Command.Descriptor,
            SharpHDL.Provenance.ProvenanceCommand.Command.Descriptor,
            DocumentationCommand.Command.Descriptor, EquivalenceCommand.Command.Descriptor,
            Ice40BitstreamRunner.Command.Descriptor, GowinBitstreamRunner.Command.Descriptor,
            VeloFormalRunner.Command.Descriptor, VerilatorRunner.Command.Descriptor,
            CertifyingBuildRunner.Command.Descriptor, TimingAttributionRunner.Command.Descriptor,
            FormalCounterexampleRunner.Command.Descriptor }
            .Concat(WorkloadCommands.All.Select(c=>c.Descriptor))
            .Concat(EditorCommands.All.Select(c=>c.Descriptor))
            .Concat(SharpHDL.Cli.DesignCommands.All.Values.Select(c => c.Descriptor))
            .Concat(new SharpHDL.Live.DebugCommands(new SharpHDL.Live.UnifiedDebugService())
                .Registrations().Select(c => c.Descriptor));
        Assert.Equal(expected.Select(item => item.McpName).Order(), tools.Select(item => item.Name).Order());
        Assert.All(tools, tool => Assert.Contains("request", tool.JsonSchema.GetRawText()));
        var absent = await client.CallToolAsync("sharphdl_demo_core",
            new Dictionary<string,object?> { ["request"]=new WorkloadRequest(NewEvidence(),NewEvidence()) });
        Assert.True(absent.IsError);
        Assert.Equal("InvalidInput",Outcome(absent).GetProperty("status").GetString());
        string cliEvidence = NewEvidence();
        var cli = await HdlToolRunner.RunAsync(Dotnet,
            ["exec", "--runtimeconfig", RuntimePath("SharpHDL.ToolCli"), AssemblyPath("SharpHDL.ToolCli"), "list"],
            AppContext.BaseDirectory, cliEvidence, TimeSpan.FromSeconds(15));
        Assert.Equal(ToolRunStatus.Success, cli.Status);
        var discovered = JsonSerializer.Deserialize<ToolCommandDescriptor[]>(
            await File.ReadAllTextAsync(Path.Combine(cliEvidence, "stdout.bin")));
        Assert.Equal(ToolCommandRegistry.Commands, discovered);
        foreach (var (mode, status, exit) in new[] { ("echo", "Success", 0), ("fail", "NonzeroExit", 23) })
        {
            string output = NewEvidence();
            var response = await client.CallToolAsync("sharphdl_tool_run", Input(mode, output, "literal ; & | λ"));
            var result = Outcome(response);
            Assert.Equal(exit != 0, response.IsError);
            Assert.Equal(status, result.GetProperty("status").GetString());
            Assert.Equal(exit, result.GetProperty("exitCode").GetInt32());
            Assert.True(File.Exists(Path.Combine(output, "manifest.json")));
            string cliOutput = NewEvidence();
            var request = (ToolRunRequest)Input(mode, cliOutput, "literal ; & | λ")["request"]!;
            string cliCapture = NewEvidence();
            var cliResult = await HdlToolRunner.RunAsync(Dotnet,
                ["exec", "--runtimeconfig", RuntimePath("SharpHDL.ToolCli"), AssemblyPath("SharpHDL.ToolCli"),
                    "run", request.EvidenceDirectory, request.WorkingDirectory, "15000",
                    request.Executable, ..request.Arguments],
                AppContext.BaseDirectory, cliCapture, TimeSpan.FromSeconds(20));
            Assert.Equal(exit, cliResult.ExitCode);
            Assert.StartsWith(status + ": ", await File.ReadAllTextAsync(Path.Combine(cliCapture,
                exit == 0 ? "stdout.bin" : "stderr.bin")));
            if (mode == "echo")
                Assert.Equal(new[] { "literal ; & | λ" }, JsonSerializer.Deserialize<string[]>(
                    await File.ReadAllTextAsync(Path.Combine(output, "stdout.bin"))));
        }
    }

    [Fact]
    public async Task Invalid_input_returns_typed_failure_and_session_remains_usable()
    {
        await using var client = await ConnectAsync();
        string output = NewEvidence();
        var input = Input("echo", output);
        input["request"] = ((ToolRunRequest)input["request"]!) with { TimeoutMilliseconds = 0 };
        var response = await client.CallToolAsync("sharphdl_tool_run", input);
        Assert.True(response.IsError);
        var result = Outcome(response);
        Assert.Equal("InvalidInput", result.GetProperty("status").GetString());
        Assert.False(Directory.Exists(output));
        Assert.Equal(87, (await client.ListToolsAsync()).Count);
    }

    [Fact]
    public async Task Malformed_protocol_argument_cannot_start_execution()
    {
        await using var client = await ConnectAsync();
        var response = await client.CallToolAsync("sharphdl_tool_run",
            new Dictionary<string, object?> { ["request"] = "not an object" });
        Assert.True(response.IsError);
        Assert.Equal(87, (await client.ListToolsAsync()).Count);
    }

    [Fact]
    public async Task Protocol_cancellation_stops_the_tool_and_retains_cancelled_manifest()
    {
        await using var client = await ConnectAsync();
        using var cancellation = new CancellationTokenSource();
        string output = NewEvidence();
        string ready = NewEvidence() + ".ready";
        Task<CallToolResult> invocation = client.CallToolAsync("sharphdl_tool_run", Input("sleep", output, ready),
            cancellationToken: cancellation.Token).AsTask();
        // External process readiness is authoritative. Bound reconciliation to
        // this test rather than relying on a fixed startup delay.
        try
        {
            for (int attempt = 0; !File.Exists(ready) && attempt < 200; attempt++)
                await Task.Delay(50);
            Assert.True(File.Exists(ready), "Tool did not signal readiness.");
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await invocation);
            string manifest = Path.Combine(output, "manifest.json");
            for (int attempt = 0; !File.Exists(manifest) && attempt < 100; attempt++)
                await Task.Delay(50);
            using var retained = JsonDocument.Parse(await File.ReadAllTextAsync(manifest));
            Assert.Equal("Cancelled", retained.RootElement.GetProperty("Status").GetString());
            Assert.Equal(87, (await client.ListToolsAsync()).Count);
        }
        finally
        {
            cancellation.Cancel();
            try { await invocation; } catch (OperationCanceledException) { }
        }
    }
}
