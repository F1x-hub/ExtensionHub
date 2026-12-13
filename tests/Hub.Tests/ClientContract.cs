#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;

// contracts/client-v2/scenario.json is one conversation between the client and
// the hub. Here it is replayed against the hub itself; client/test/contract.test.ts
// replays the same file against the fake hub the client tests run on. A change
// of the protocol that the scenario covers fails one of the two.
internal static partial class HubTests
{
    private static readonly Regex ProofFileName = new("^hub-proof-[0-9a-f]{16}\\.json$");

    private static void ClientContract()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "contracts", "client-v2", "scenario.json");
        using var scenario = JsonDocument.Parse(File.ReadAllText(path));
        var root = scenario.RootElement;
        Same(2, root.GetProperty("protocolVersion").GetInt32(), "scenario protocol version");
        var product = Products.Find(root.GetProperty("productId").GetString()!) ?? throw new Exception("Hub test failed: the scenario names an unknown product.");

        // shapes.json holds the field names of every answer, recorded from this
        // hub: HUB_CONTRACT_RECORD=<path of shapes.json> writes it anew. The fake
        // hub of the client tests must answer with the same fields.
        var recordPath = Environment.GetEnvironmentVariable("HUB_CONTRACT_RECORD");
        var recording = !string.IsNullOrWhiteSpace(recordPath);
        var shapesPath = Path.Combine(AppContext.BaseDirectory, "contracts", "client-v2", "shapes.json");
        using var shapes = recording ? null : JsonDocument.Parse(File.ReadAllText(shapesPath));
        var recorded = new List<(string Name, SortedDictionary<string, string[]> Shape)>();

        using var world = new TestWorld();
        // A proof is read when the hub names its file, the way the client does
        // it: the hub removes the file as soon as the proof is used.
        string? folderProof = null, confirmProof = null;
        var requests = 0;

        foreach (var step in root.GetProperty("steps").EnumerateArray())
        {
            if (step.TryGetProperty("event", out var happened))
            {
                switch (happened.GetString())
                {
                    case "connect":
                        Connect(world, product, step.GetProperty("version").GetString()!);
                        break;
                    case "publish":
                        var version = step.GetProperty("version").GetString()!;
                        world.Publish(product, version, world.ReleaseZip(product, version));
                        break;
                    case "executor":
                        Program.ExecuteOperation(product, Journal(product).OperationId);
                        break;
                    case "clock":
                        world.Offset += TimeSpan.FromHours(step.GetProperty("hours").GetDouble());
                        break;
                    case "publishHub":
                        world.PublishHub(step.TryGetProperty("version", out var hubVersion) ? hubVersion.GetString()! : Program.UpdaterVersion, new string('c', 64), 1000);
                        break;
                    default:
                        throw new Exception("Hub test failed: unknown scenario event " + happened.GetString());
                }
                continue;
            }

            requests++;
            var name = step.GetProperty("name").GetString();
            var requestId = "contract-" + requests;
            var request = new Dictionary<string, object?>
            {
                ["protocolVersion"] = 2, ["productId"] = product.Id, ["requestId"] = requestId
            };
            foreach (var field in step.GetProperty("request").EnumerateObject())
            {
                request[field.Name] = field.Value.ValueKind == JsonValueKind.String
                    ? field.Value.GetString() switch
                    {
                        "<folder proof>" => folderProof ?? throw new Exception($"Hub test failed: step \"{name}\": no folder proof was given yet."),
                        "<confirm proof>" => confirmProof ?? throw new Exception($"Hub test failed: step \"{name}\": no confirm proof was given yet."),
                        var text => text
                    }
                    : field.Value;
            }

            var answer = TestWorld.Call(product, request);
            var where = $"step \"{name}\"";
            Check(recorded.All(item => item.Name != name), where + ": the name is used twice");
            var shape = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
            ShapeOf(answer, "", shape);
            recorded.Add((name!, shape));
            if (!recording)
            {
                Check(shapes!.RootElement.TryGetProperty(name!, out var expectedShape), where + ": shapes.json has no such step");
                Same(expectedShape.GetRawText(), JsonSerializer.Serialize(shape), where + ": fields of the answer");
            }
            Same(2, answer.TryGetProperty("protocolVersion", out var protocol) && protocol.ValueKind == JsonValueKind.Number ? protocol.GetInt32() : 0,
                where + ": protocol version");
            Same(product.Id, Text(answer, "productId"), where + ": product");
            Same(requestId, Text(answer, "requestId"), where + ": request id");
            Same(Program.UpdaterVersion, Text(answer, "hubVersion"), where + ": hub version");
            var mismatch = Mismatch(step.GetProperty("answer"), answer, "answer");
            Check(mismatch is null, $"{where}: {mismatch}; the hub answered {answer.GetRawText()}");
            if (step.TryGetProperty("absent", out var absent))
                foreach (var item in absent.EnumerateArray())
                    Check(At(answer, item.GetString()!) is null, $"{where}: {item.GetString()} must be absent; the hub answered {answer.GetRawText()}");

            if (Text(answer, "proofFile") is { } proofFile) folderProof = ProofNonce(world, product, proofFile) ?? folderProof;
            if (At(answer, "operation.confirmProofFile") is { ValueKind: JsonValueKind.String } confirmFile)
                confirmProof = ProofNonce(world, product, confirmFile.GetString()!) ?? confirmProof;
        }
        Check(requests >= 50, "the scenario was replayed");
        if (recording)
        {
            var lines = recorded.Select(item => $"  {JsonSerializer.Serialize(item.Name)}: {JsonSerializer.Serialize(item.Shape)}");
            File.WriteAllText(recordPath!, "{\n" + string.Join(",\n", lines) + "\n}\n");
        }
        else Same(recorded.Count, shapes!.RootElement.EnumerateObject().Count(), "shapes.json has a step the scenario lost");
    }

    private static string? ProofNonce(TestWorld world, Product product, string file)
    {
        var path = Path.Combine(world.Folder(product), file);
        if (!ProofFileName.IsMatch(file) || !File.Exists(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("nonce").GetString();
    }

    // Field names of an answer: "" for the answer itself, a dotted path for
    // every object inside it.
    private static void ShapeOf(JsonElement value, string path, SortedDictionary<string, string[]> shape)
    {
        shape[path] = value.EnumerateObject().Select(field => field.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        foreach (var field in value.EnumerateObject())
            if (field.Value.ValueKind == JsonValueKind.Object) ShapeOf(field.Value, path == "" ? field.Name : path + "." + field.Name, shape);
    }

    private static JsonElement? At(JsonElement answer, string path)
    {
        var value = answer;
        foreach (var part in path.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out var next)) return null;
            value = next;
        }
        return value;
    }

    // The scenario names what an answer must contain; fields it does not name
    // are free. "<string>", "<number>" and "<proof file>" stand for any value
    // of that kind.
    private static string? Mismatch(JsonElement expected, JsonElement? actual, string path)
    {
        var got = actual is { } present ? present.GetRawText() : "nothing";
        if (expected.ValueKind == JsonValueKind.Object)
        {
            if (actual is not { ValueKind: JsonValueKind.Object } container) return $"{path}: expected an object, got {got}";
            foreach (var field in expected.EnumerateObject())
            {
                var found = Mismatch(field.Value, container.TryGetProperty(field.Name, out var value) ? value : null, path + "." + field.Name);
                if (found is not null) return found;
            }
            return null;
        }
        if (expected.ValueKind == JsonValueKind.String)
        {
            var text = actual is { ValueKind: JsonValueKind.String } ? actual.Value.GetString() : null;
            switch (expected.GetString())
            {
                case "<string>": return string.IsNullOrEmpty(text) ? $"{path}: expected a string, got {got}" : null;
                case "<number>": return actual is { ValueKind: JsonValueKind.Number } ? null : $"{path}: expected a number, got {got}";
                case "<proof file>": return text is not null && ProofFileName.IsMatch(text) ? null : $"{path}: expected a proof file name, got {got}";
                default: return text == expected.GetString() ? null : $"{path}: expected {expected.GetRawText()}, got {got}";
            }
        }
        return actual is { } same && same.ValueKind == expected.ValueKind && same.GetRawText() == expected.GetRawText()
            ? null
            : $"{path}: expected {expected.GetRawText()}, got {got}";
    }
}
