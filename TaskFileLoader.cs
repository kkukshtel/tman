using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tman;

/// <summary>
/// Finds and parses VS Code style tasks.json files (JSON with comments and trailing commas).
/// </summary>
public sealed class TaskFileLoader
{
    static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    static readonly string[] PlatformKeys = ["windows", "osx", "linux"];

    static readonly string PlatformKey =
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";

    public TaskFileLoader(string target)
    {
        var full = Path.GetFullPath(target);
        if (File.Exists(full))
        {
            RootDirectory = Path.GetDirectoryName(full)!;
            Candidates = [full];
        }
        else
        {
            RootDirectory = full;
            Candidates =
            [
                Path.Combine(full, ".vscode", "tasks.json"),
                Path.Combine(full, "tasks.json"),
            ];
        }
    }

    public string RootDirectory { get; }

    /// <summary>The tasks.json paths that are read when they exist, and watched for changes.</summary>
    public IReadOnlyList<string> Candidates { get; }

    /// <summary>A cheap fingerprint of the candidate files. It changes when one is created, deleted or written.</summary>
    public string ComputeSignature() => string.Join('|', Candidates.Select(path =>
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-";
        }
        catch (IOException)
        {
            return "?";
        }
    }));

    public TaskCatalog Load()
    {
        // Take the signature first, so a write that lands mid-read still triggers another reload.
        var signature = ComputeSignature();
        var files = Candidates.Where(File.Exists).Select(LoadFile).ToList();
        return new TaskCatalog(files, signature);
    }

    static TaskFile LoadFile(string path)
    {
        var source = new TaskSource(path, WorkspaceFolderFor(path));
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
                return new TaskFile(source, [], new Dictionary<string, InputDefinition>(), null);

            if (JsonNode.Parse(text, documentOptions: JsonOptions) is not JsonObject root)
                return Failed(source, "expected a JSON object at the top level");

            return Parse(source, root);
        }
        catch (JsonException ex)
        {
            // System.Text.Json counts lines and columns from zero and appends them to the message.
            var message = ex.Message;
            var suffix = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
            if (suffix >= 0) message = message[..suffix];
            return Failed(source, ex.LineNumber is { } line
                ? $"line {line + 1}, column {ex.BytePositionInLine + 1}: {message}"
                : message);
        }
        catch (IOException ex)
        {
            return Failed(source, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Failed(source, ex.Message);
        }
    }

    static TaskFile Failed(TaskSource source, string error) =>
        new(source, [], new Dictionary<string, InputDefinition>(), error);

    /// <summary>.vscode/tasks.json belongs to the folder above .vscode; any other tasks.json to its own folder.</summary>
    static string WorkspaceFolderFor(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        return Path.GetFileName(dir) == ".vscode" ? Path.GetDirectoryName(dir)! : dir;
    }

    static TaskFile Parse(TaskSource source, JsonObject root)
    {
        root = ApplyPlatform(root);
        var globalOptions = root["options"] as JsonObject;
        var globalPresentation = root["presentation"] as JsonObject;

        var tasks = new List<TaskDefinition>();
        if (root["tasks"] is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is JsonObject task)
                    tasks.Add(ParseTask(source, ApplyPlatform(task), globalOptions, globalPresentation, i));
            }
        }

        var inputs = new Dictionary<string, InputDefinition>(StringComparer.Ordinal);
        if (root["inputs"] is JsonArray inputArray)
        {
            foreach (var node in inputArray.OfType<JsonObject>())
            {
                if (ParseInput(node) is { } input)
                    inputs[input.Id] = input;
            }
        }

        return new TaskFile(source, tasks, inputs, null);
    }

    static TaskDefinition ParseTask(
        TaskSource source, JsonObject t, JsonObject? globalOptions, JsonObject? globalPresentation, int index)
    {
        var type = Str(t["type"]);
        var command = ParseArg(t["command"]);
        var script = Str(t["script"]);
        var label = Str(t["label"])
            ?? Str(t["taskName"])
            ?? (type == "npm" && script is not null ? $"npm: {script}" : null)
            ?? command?.Value
            ?? $"Task {index + 1}";

        var options = t["options"] as JsonObject;
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        AddEnv(env, globalOptions?["env"]);
        AddEnv(env, options?["env"]);
        var shell = (options?["shell"] ?? globalOptions?["shell"]) as JsonObject;
        var (groupKind, isDefault) = ParseGroup(t["group"]);
        var presentation = t["presentation"] as JsonObject;

        return new TaskDefinition
        {
            Label = label,
            Source = source,
            // VS Code wants an explicit type; treating a missing one as "shell" is the forgiving choice.
            Type = type ?? "shell",
            Command = command,
            Args = t["args"] is JsonArray args ? args.Select(ParseArg).OfType<TaskArg>().ToList() : [],
            Cwd = Str(options?["cwd"]) ?? Str(globalOptions?["cwd"]),
            Env = env,
            ShellExecutable = Str(shell?["executable"]),
            ShellArgs = shell?["args"] is JsonArray shellArgs ? shellArgs.Select(Scalar).OfType<string>().ToList() : null,
            GroupKind = groupKind,
            IsDefaultInGroup = isDefault,
            Detail = Str(t["detail"]),
            Hidden = Bool(t["hide"]) ?? false,
            IsBackground = Bool(t["isBackground"]) ?? false,
            DependsOn = ParseDependsOn(t["dependsOn"]),
            DependsSequential = Str(t["dependsOrder"]) == "sequence",
            CloseOnExit = Bool(presentation?["close"]) ?? Bool(globalPresentation?["close"]) ?? false,
            NpmScript = script,
            NpmPath = Str(t["path"]),
        };
    }

    static InputDefinition? ParseInput(JsonObject o)
    {
        if (Str(o["id"]) is not { } id) return null;

        var options = new List<InputOption>();
        if (o["options"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (Scalar(node) is { } value)
                    options.Add(new InputOption(value, value));
                else if (node is JsonObject option && Scalar(option["value"]) is { } optionValue)
                    options.Add(new InputOption(Scalar(option["label"]) ?? optionValue, optionValue));
            }
        }

        return new InputDefinition(
            id,
            Str(o["type"]) ?? "promptString",
            Str(o["description"]),
            Scalar(o["default"]),
            Bool(o["password"]) ?? false,
            options);
    }

    /// <summary>A string, an array of strings (joined with spaces), or { "value": ..., "quoting": ... }.</summary>
    static TaskArg? ParseArg(JsonNode? node) => node switch
    {
        JsonObject o => ParseArg(o["value"]) is { } inner ? inner with { Quoting = Str(o["quoting"]) } : null,
        JsonArray a => new TaskArg(string.Join(' ', a.Select(Scalar).OfType<string>()), null),
        _ => Scalar(node) is { } s ? new TaskArg(s, null) : null,
    };

    static (string? Kind, bool IsDefault) ParseGroup(JsonNode? node) => node switch
    {
        JsonObject o => (Str(o["kind"]), Bool(o["isDefault"]) ?? Str(o["isDefault"]) is not null),
        _ => (Str(node), false),
    };

    static IReadOnlyList<TaskReference> ParseDependsOn(JsonNode? node)
    {
        static TaskReference? One(JsonNode? n) => n switch
        {
            JsonObject o => new TaskReference(Str(o["label"]), Str(o["type"]), Str(o["script"])),
            _ => Str(n) is { } label ? new TaskReference(label, null, null) : null,
        };

        return node is JsonArray array
            ? array.Select(One).OfType<TaskReference>().ToList()
            : One(node) is { } single ? [single] : [];
    }

    static void AddEnv(Dictionary<string, string> env, JsonNode? node)
    {
        if (node is not JsonObject o) return;
        foreach (var (key, value) in o)
        {
            if (Scalar(value) is { } s) env[key] = s;
        }
    }

    /// <summary>Returns a copy with the current platform's "osx"/"linux"/"windows" section merged over the base.</summary>
    static JsonObject ApplyPlatform(JsonObject source)
    {
        var result = (JsonObject)source.DeepClone();
        foreach (var key in PlatformKeys) result.Remove(key);
        if (source[PlatformKey] is JsonObject overrides) Merge(result, overrides);
        return result;
    }

    static void Merge(JsonObject target, JsonObject overrides)
    {
        foreach (var (key, value) in overrides)
        {
            if (target[key] is JsonObject existing && value is JsonObject nested)
                Merge(existing, nested);
            else
                target[key] = value?.DeepClone();
        }
    }

    static string? Str(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    static bool? Bool(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        }
        : null;

    static string? Scalar(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToJsonString(),
            _ => null,
        }
        : null;
}
