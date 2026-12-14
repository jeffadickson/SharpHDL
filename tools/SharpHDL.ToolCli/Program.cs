using SharpHDL.Tooling;
using System.Globalization;
using System.Text.Json;

if (args is ["workloads"])
{
    Console.WriteLine(JsonSerializer.Serialize(WorkloadCommands.All.Select(x=>x.Descriptor)));
    return 0;
}
if (args is ["workload",var id,var json])
{
    var operation=WorkloadCommands.All.SingleOrDefault(x=>x.Descriptor.Id==id);
    if(operation==null){Console.Error.WriteLine("Unknown workload.");return 2;}
    using var source=new CancellationTokenSource();
    Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;source.Cancel();};
    try
    {
        var input=JsonSerializer.Deserialize<WorkloadRequest>(json,JsonSerializerOptions.Web);
        var outcome=await operation.InvokeAsync(input!,source.Token);
        Console.WriteLine(JsonSerializer.Serialize(outcome,JsonSerializerOptions.Web));
        return outcome.ExitCode;
    }
    catch(JsonException ex){Console.Error.WriteLine(ex.Message);return 2;}
}

// CLI syntax remains an adapter. Registry validation is shared with automation.
if (args is ["list"])
{
    Console.WriteLine(JsonSerializer.Serialize(ToolCommandRegistry.Commands));
    return 0;
}
if (args.Length < 5 || args[0] != "run" ||
    !int.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int timeout))
{
    Console.Error.WriteLine("InvalidInput: Usage: run <new-artifact-directory> <working-directory> <timeout-ms> <executable-or-name> [arguments...]");
    return 2;
}

using var cancelled = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancelled.Cancel(); };
Console.CancelKeyPress += cancel;
try
{
    var request = new ToolRunRequest(args[4], args[5..], args[2], args[1], timeout);
    var result = await ToolCommandRegistry.InvokeAsync(ToolCommandRegistry.RunId, request, cancelled.Token);
    var output = result.ExitCode == 0 ? Console.Out : Console.Error;
    output.WriteLine($"{result.Status}: {result.Diagnostic}");
    return result.ExitCode;
}
finally
{
    Console.CancelKeyPress -= cancel;
}
