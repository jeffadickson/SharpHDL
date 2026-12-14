using SharpHDL.Tooling;
using Xunit;

namespace SharpHDL.CommandTests;

/// <summary>Check every fixed operation before allowing any external process.</summary>
public sealed class WorkloadTests
{
    [Fact]
    public async Task Each_launcher_rejects_missing_inputs_and_preserves_cancellation()
    {
        Assert.Equal(19,WorkloadCommands.All.Count);
        var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        foreach(var command in WorkloadCommands.All)
        {
            var request=new WorkloadRequest(path,path);
            var result=await command.InvokeAsync(request,default);
            Assert.Equal(ToolCommandStatus.InvalidInput,result.Status);
            Assert.Equal(command.Descriptor.Id,result.Operation);
            Assert.Equal(ToolCommandStatus.Cancelled,(await command.InvokeAsync(request,new(true))).Status);
            Assert.False(Directory.Exists(path));
        }
    }

    [Fact]
    public async Task Fuzz_requires_bounded_duration_and_explicit_Windows_opt_in()
    {
        var root=Directory.CreateTempSubdirectory();
        try
        {
            var tools=root.CreateSubdirectory("tools");
            File.WriteAllText(Path.Combine(tools.FullName,"run-z80-fuzz.sh"),"exit 99");
            var fuzz=WorkloadCommands.All.Single(c=>c.Descriptor.Id=="sharphdl.fuzz.z80");
            var path=Path.Combine(root.FullName,"evidence");
            var request=new WorkloadRequest(root.FullName,path,UseWsl:true);
            foreach(int seconds in new[]{0,3601})
                Assert.Equal(ToolCommandStatus.InvalidInput,(await fuzz.InvokeAsync(request with {Seconds=seconds},default)).Status);
            if(OperatingSystem.IsWindows())
            {
                Assert.Equal(ToolCommandStatus.InvalidInput,(await fuzz.InvokeAsync(request,default)).Status);
                Assert.Equal(ToolCommandStatus.InvalidInput,(await fuzz.InvokeAsync(request with {UseWsl=false},default)).Status);
            }
            Assert.False(Directory.Exists(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Editor_protocol_rejects_non_object_payloads()
    {
        Assert.Equal(30,EditorCommands.All.Count);
        foreach(var command in EditorCommands.All)
        {
            var result=await command.InvokeAsync(new(Arguments:System.Text.Json.JsonSerializer.SerializeToElement(7)),default);
            Assert.Equal("InvalidInput",result.Status);
        }
    }
}
