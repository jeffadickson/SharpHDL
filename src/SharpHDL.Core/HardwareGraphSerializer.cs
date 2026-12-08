using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SharpHDL.Core;

/// <summary>
/// Railway outcome of canonical hardware IR deserialization &amp; schema validation (<c>IR-001</c>).
/// </summary>
public sealed record HardwareGraphSerializationResult(
    bool Success,
    HardwareGraph? Graph,
    IReadOnlyList<HardwareMemoryPort> Memories,
    string? Sha256Digest,
    IReadOnlyList<string> Diagnostics)
{
    public static HardwareGraphSerializationResult Fail(params string[] diagnostics) =>
        new(false, null, Array.Empty<HardwareMemoryPort>(), null, Array.AsReadOnly(diagnostics));
}

/// <summary>
/// Deterministic JSON serializer, validator, and SHA-256 fingerprint calculator
/// for versioned canonical <see cref="HardwareGraph"/> IR and <see cref="HardwareMemoryPort"/> tables.
/// </summary>
public static class HardwareGraphSerializer
{
    private static readonly JsonWriterOptions WriterOpts = new() { Indented = true };

    public static string Serialize(HardwareGraph graph, IReadOnlyList<HardwareMemoryPort>? memories = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var memList = memories is null
            ? Array.Empty<HardwareMemoryPort>()
            : memories.OrderBy(m => m.Name, StringComparer.Ordinal).ToArray();

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOpts))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", graph.SchemaVersion);

            w.WriteStartArray("nodes");
            foreach (var n in graph.Nodes)
            {
                w.WriteStartObject();
                w.WriteNumber("id", n.Id);
                w.WriteString("operation", n.Operation.ToString());
                w.WriteNumber("width", n.Type.Width);
                w.WriteBoolean("signed", n.Type.Signed);

                w.WriteStartArray("operands");
                foreach (var op in n.Operands)
                    w.WriteNumberValue(op);
                w.WriteEndArray();

                if (n.ConstantValue.HasValue)
                    w.WriteString("constantValue", n.ConstantValue.Value.ToString(CultureInfo.InvariantCulture));
                else
                    w.WriteNull("constantValue");

                if (n.Name is not null)
                    w.WriteString("name", n.Name);
                else
                    w.WriteNull("name");

                w.WriteNumber("offset", n.Offset);

                if (n.Table is not null)
                {
                    w.WriteStartArray("table");
                    foreach (var v in n.Table)
                        w.WriteStringValue(v.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndArray();
                }
                else
                {
                    w.WriteNull("table");
                }

                if (n.MemoryName is not null)
                    w.WriteString("memoryName", n.MemoryName);
                else
                    w.WriteNull("memoryName");

                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("stateInputNodeIds");
            foreach (int sid in graph.StateInputNodeIds.OrderBy(x => x))
                w.WriteNumberValue(sid);
            w.WriteEndArray();

            w.WriteStartArray("memories");
            foreach (var mem in memList)
            {
                w.WriteStartObject();
                w.WriteString("name", mem.Name);
                w.WriteNumber("width", mem.Width);
                w.WriteNumber("addressNode", mem.AddressNode);
                w.WriteNumber("writeEnableNode", mem.WriteEnableNode);
                w.WriteNumber("writeDataNode", mem.WriteDataNode);
                w.WriteString("implementation", mem.Implementation.ToString());

                w.WriteStartArray("initial");
                foreach (var cell in mem.Initial)
                    w.WriteStringValue(cell.ToString(CultureInfo.InvariantCulture));
                w.WriteEndArray();

                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string ComputeSha256(HardwareGraph graph, IReadOnlyList<HardwareMemoryPort>? memories = null)
    {
        string json = Serialize(graph, memories);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static HardwareGraphSerializationResult Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return HardwareGraphSerializationResult.Fail("Serialized HardwareGraph JSON must not be empty.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return HardwareGraphSerializationResult.Fail($"Invalid HardwareGraph JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return HardwareGraphSerializationResult.Fail("HardwareGraph JSON root must be an object.");

            if (!root.TryGetProperty("schemaVersion", out var verProp) || verProp.ValueKind != JsonValueKind.Number || !verProp.TryGetInt32(out int schemaVersion))
                return HardwareGraphSerializationResult.Fail("HardwareGraph JSON is missing integer property 'schemaVersion'.");

            if (schemaVersion != HardwareGraph.CurrentSchemaVersion)
                return HardwareGraphSerializationResult.Fail(
                    $"Unsupported HardwareGraph schemaVersion {schemaVersion}; expected version {HardwareGraph.CurrentSchemaVersion}.");

            if (!root.TryGetProperty("nodes", out var nodesProp) || nodesProp.ValueKind != JsonValueKind.Array)
                return HardwareGraphSerializationResult.Fail("HardwareGraph JSON is missing 'nodes' array.");

            var nodes = new List<HardwareNode>();
            int idx = 0;
            foreach (var nElem in nodesProp.EnumerateArray())
            {
                if (nElem.ValueKind != JsonValueKind.Object)
                    return HardwareGraphSerializationResult.Fail($"Node entry #{idx} is not a JSON object.");

                if (!nElem.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out int id))
                    return HardwareGraphSerializationResult.Fail($"Node #{idx} missing integer 'id'.");

                if (!nElem.TryGetProperty("operation", out var opProp) || opProp.ValueKind != JsonValueKind.String
                    || !Enum.TryParse<HardwareOperation>(opProp.GetString(), ignoreCase: false, out var op) || !Enum.IsDefined(op))
                    return HardwareGraphSerializationResult.Fail($"Node {id} has missing or unknown 'operation'.");

                if (!nElem.TryGetProperty("width", out var wProp) || !wProp.TryGetInt32(out int width))
                    return HardwareGraphSerializationResult.Fail($"Node {id} missing integer 'width'.");

                if (!nElem.TryGetProperty("signed", out var sProp) || sProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return HardwareGraphSerializationResult.Fail($"Node {id} missing boolean 'signed'.");
                bool isSigned = sProp.GetBoolean();

                if (!nElem.TryGetProperty("operands", out var opsProp) || opsProp.ValueKind != JsonValueKind.Array)
                    return HardwareGraphSerializationResult.Fail($"Node {id} missing 'operands' array.");

                var operands = new List<int>();
                foreach (var oEl in opsProp.EnumerateArray())
                {
                    if (!oEl.TryGetInt32(out int opId))
                        return HardwareGraphSerializationResult.Fail($"Node {id} contains non-integer operand.");
                    operands.Add(opId);
                }

                BigInteger? constVal = null;
                if (nElem.TryGetProperty("constantValue", out var cProp) && cProp.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseBigInt(cProp, out var parsed))
                        return HardwareGraphSerializationResult.Fail($"Node {id} has invalid 'constantValue'.");
                    constVal = parsed;
                }

                string? name = null;
                if (nElem.TryGetProperty("name", out var nameProp) && nameProp.ValueKind != JsonValueKind.Null)
                {
                    if (nameProp.ValueKind != JsonValueKind.String)
                        return HardwareGraphSerializationResult.Fail($"Node {id} 'name' must be a string or null.");
                    name = nameProp.GetString();
                }

                int offset = 0;
                if (nElem.TryGetProperty("offset", out var offProp) && offProp.ValueKind != JsonValueKind.Null)
                {
                    if (!offProp.TryGetInt32(out offset))
                        return HardwareGraphSerializationResult.Fail($"Node {id} 'offset' must be an integer.");
                }

                IReadOnlyList<BigInteger>? table = null;
                if (nElem.TryGetProperty("table", out var tblProp) && tblProp.ValueKind != JsonValueKind.Null)
                {
                    if (tblProp.ValueKind != JsonValueKind.Array)
                        return HardwareGraphSerializationResult.Fail($"Node {id} 'table' must be an array or null.");
                    var tblList = new List<BigInteger>();
                    foreach (var tv in tblProp.EnumerateArray())
                    {
                        if (!TryParseBigInt(tv, out var entry))
                            return HardwareGraphSerializationResult.Fail($"Node {id} 'table' contains invalid integer entry.");
                        tblList.Add(entry);
                    }
                    table = Array.AsReadOnly(tblList.ToArray());
                }

                string? memName = null;
                if (nElem.TryGetProperty("memoryName", out var memNameProp) && memNameProp.ValueKind != JsonValueKind.Null)
                {
                    if (memNameProp.ValueKind != JsonValueKind.String)
                        return HardwareGraphSerializationResult.Fail($"Node {id} 'memoryName' must be a string or null.");
                    memName = memNameProp.GetString();
                }

                nodes.Add(new HardwareNode(
                    id,
                    op,
                    new HardwareType(width, isSigned),
                    operands,
                    constVal,
                    name,
                    offset,
                    table,
                    memName));
                idx++;
            }

            var stateIds = new List<int>();
            if (root.TryGetProperty("stateInputNodeIds", out var sidProp))
            {
                if (sidProp.ValueKind != JsonValueKind.Array)
                    return HardwareGraphSerializationResult.Fail("'stateInputNodeIds' must be an array.");
                foreach (var sEl in sidProp.EnumerateArray())
                {
                    if (!sEl.TryGetInt32(out int sid))
                        return HardwareGraphSerializationResult.Fail("'stateInputNodeIds' contains a non-integer value.");
                    stateIds.Add(sid);
                }
            }

            var mems = new List<HardwareMemoryPort>();
            if (root.TryGetProperty("memories", out var memsProp))
            {
                if (memsProp.ValueKind != JsonValueKind.Array)
                    return HardwareGraphSerializationResult.Fail("'memories' must be an array.");
                foreach (var mEl in memsProp.EnumerateArray())
                {
                    if (mEl.ValueKind != JsonValueKind.Object)
                        return HardwareGraphSerializationResult.Fail("Memory entry is not a JSON object.");

                    if (!mEl.TryGetProperty("name", out var mnProp) || mnProp.ValueKind != JsonValueKind.String)
                        return HardwareGraphSerializationResult.Fail("Memory entry missing string 'name'.");
                    string mName = mnProp.GetString()!;

                    if (!mEl.TryGetProperty("width", out var mwProp) || !mwProp.TryGetInt32(out int mWidth)
                        || !mEl.TryGetProperty("addressNode", out var maProp) || !maProp.TryGetInt32(out int mAddr)
                        || !mEl.TryGetProperty("writeEnableNode", out var mweProp) || !mweProp.TryGetInt32(out int mWe)
                        || !mEl.TryGetProperty("writeDataNode", out var mwdProp) || !mwdProp.TryGetInt32(out int mWd))
                        return HardwareGraphSerializationResult.Fail($"Memory '{mName}' has missing or invalid integer metadata.");

                    var impl = HardwareMemoryImplementation.Auto;
                    if (mEl.TryGetProperty("implementation", out var implProp) && implProp.ValueKind != JsonValueKind.Null)
                    {
                        if (implProp.ValueKind != JsonValueKind.String
                            || !Enum.TryParse<HardwareMemoryImplementation>(implProp.GetString(), ignoreCase: false, out impl)
                            || !Enum.IsDefined(impl))
                            return HardwareGraphSerializationResult.Fail($"Memory '{mName}' has invalid 'implementation'.");
                    }

                    if (!mEl.TryGetProperty("initial", out var initProp) || initProp.ValueKind != JsonValueKind.Array)
                        return HardwareGraphSerializationResult.Fail($"Memory '{mName}' missing 'initial' array.");

                    var init = new List<BigInteger>();
                    foreach (var iv in initProp.EnumerateArray())
                    {
                        if (!TryParseBigInt(iv, out var cell))
                            return HardwareGraphSerializationResult.Fail($"Memory '{mName}' initial array contains invalid integer.");
                        init.Add(cell);
                    }

                    try
                    {
                        mems.Add(new HardwareMemoryPort(mName, mWidth, mAddr, mWe, mWd, init, impl));
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                    {
                        return HardwareGraphSerializationResult.Fail(ex.Message);
                    }
                }
            }

            HardwareGraph graph;
            try
            {
                graph = new HardwareGraph(nodes, stateIds);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return HardwareGraphSerializationResult.Fail(ex.Message);
            }

            var roMems = new ReadOnlyCollection<HardwareMemoryPort>(mems);
            string digest = ComputeSha256(graph, roMems);
            return new HardwareGraphSerializationResult(true, graph, roMems, digest, Array.Empty<string>());
        }
    }

    private static bool TryParseBigInt(JsonElement element, out BigInteger value)
    {
        if (element.ValueKind == JsonValueKind.String)
            return BigInteger.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out long l))
        {
            value = l;
            return true;
        }
        value = BigInteger.Zero;
        return false;
    }
}
