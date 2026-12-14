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
