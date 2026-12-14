using System.Text.Json;
using ModelContextProtocol.Client;

// Use real stdio discovery. Keep each response in the same format consumed
// by qualify-workloads.fsx and never overwrite an earlier attempt.
if(args.Length<3 || !File.Exists(args[0]) || !Directory.Exists(args[1]) || !Directory.Exists(args[2]))
    throw new ArgumentException("Supply MCP assembly, disposable checkout and existing evidence root.");
var workspace=Path.GetFullPath(args[1]);
var root=Path.GetFullPath(args[2]);
var rom=Path.Combine(workspace,"generated","tinyrisc","hello_world.hex");
if(!File.Exists(rom)) throw new ArgumentException("Missing TinyRISC ROM.");
using var stop=new CancellationTokenSource();
Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
await using var client=await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions {
    Name="SharpHDL qualification",Command="dotnet",Arguments=[Path.GetFullPath(args[0])]
}),cancellationToken:stop.Token);
var tools=await client.ListToolsAsync(cancellationToken:stop.Token);
var inventory=tools.Where(t=>new[]{"sharphdl_demo_","sharphdl_bench_","sharphdl_fuzz_"}
    .Any(prefix=>t.Name.StartsWith(prefix,StringComparison.Ordinal)))
    .Select(t=>new {Id=string.Join(".",t.Name.Split('_',3)),McpName=t.Name})
    .OrderBy(t=>t.Id,StringComparer.Ordinal).ToArray();
if(inventory.Length!=19 || inventory.Select(t=>t.Id).Distinct().Count()!=19)
    throw new InvalidOperationException("Expected 19 distinct workloads.");
var requested=args.Skip(3).ToArray();
if(requested.Except(inventory.Select(t=>t.Id)).Any())
    throw new ArgumentException("Unknown workload.");
void Save(string path,object data)
{
    using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write);
    JsonSerializer.Serialize(stream,data);
}
var index=Path.Combine(root,"ids.json");
if(!File.Exists(index)) Save(index,inventory);
else if(File.ReadAllText(index)!=JsonSerializer.Serialize(inventory))
    throw new InvalidOperationException("Discovery changed between batches.");
int failed=0;
foreach(var item in inventory.Where(x=>requested.Length==0 || requested.Contains(x.Id)))
{
    string folder=Path.Combine(root,item.Id["sharphdl.".Length..]);
    if(Directory.Exists(folder)) throw new IOException("Evidence exists at "+folder);
    Directory.CreateDirectory(folder);
    var request=new {workspace,outputDirectory=folder,evidenceDirectory=Path.Combine(folder,"ev"),
        rom,cycles=200000,trials=3,seconds=180,timeoutMilliseconds=3600000,useWsl=OperatingSystem.IsWindows()};
    Save(Path.Combine(folder,"request.json"),request);
    Console.WriteLine($"Starting {item.Id} at {DateTimeOffset.UtcNow:O}");
    var response=await client.CallToolAsync(item.McpName,new Dictionary<string,object?> {["request"]=request},
        cancellationToken:stop.Token);
    if(response.StructuredContent is not {} body)
    {
        Save(Path.Combine(folder,"protocol-error.json"),response);
        failed++;
        continue;
    }
    Save(Path.Combine(folder,"result"),body);
    var result=JsonSerializer.SerializeToElement(body);
    bool success=response.IsError!=true && result.GetProperty("status").GetString()=="Success" &&
        result.GetProperty("operation").GetString()==item.Id;
    if(!success) failed++;
    Console.WriteLine($"{item.Id} {result.GetProperty("diagnostic").GetString()}");
}
return failed==0 ? 0 : 1;
