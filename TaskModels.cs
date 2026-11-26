namespace Tman;

/// <summary>A tasks.json file and the workspace folder its ${workspaceFolder} refers to.</summary>
public sealed record TaskSource(string FilePath, string WorkspaceFolder)
{
    public string DisplayPath => Path.GetRelativePath(WorkspaceFolder, FilePath);
}

/// <summary>A command or argument, with the optional VS Code quoting mode ("escape", "strong", "weak").</summary>
public sealed record TaskArg(string Value, string? Quoting);

/// <summary>An entry in dependsOn: a label, or a task identifier such as { "type": "npm", "script": "build" }.</summary>
public sealed record TaskReference(string? Label, string? Type, string? Script)
{
    public override string ToString() => Label ?? $"{Type}: {Script}";
}

public sealed class TaskDefinition
{
    public required string Label { get; init; }
    public required TaskSource Source { get; init; }
    public string Type { get; init; } = "shell";
    public TaskArg? Command { get; init; }
    public IReadOnlyList<TaskArg> Args { get; init; } = [];
    public string? Cwd { get; init; }
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();
    public string? ShellExecutable { get; init; }
    public IReadOnlyList<string>? ShellArgs { get; init; }
    public string? GroupKind { get; init; }
    public bool IsDefaultInGroup { get; init; }
    public string? Detail { get; init; }
    public bool Hidden { get; init; }
    public bool IsBackground { get; init; }
    public IReadOnlyList<TaskReference> DependsOn { get; init; } = [];
    public bool DependsSequential { get; init; }
    public bool CloseOnExit { get; init; }
    public string? NpmScript { get; init; }
    public string? NpmPath { get; init; }

    public string Key => $"{Source.FilePath}::{Label}";

    public bool HasCommand => Type == "npm"
        ? !string.IsNullOrWhiteSpace(NpmScript)
        : !string.IsNullOrWhiteSpace(Command?.Value);

    /// <summary>The command as written in tasks.json, before variables are expanded.</summary>
    public string RawCommandLine
    {
        get
        {
            if (Type == "npm") return NpmScript is null ? "" : $"npm run {NpmScript}";
            if (Command is null) return DependsOn.Count > 0 ? "→ " + string.Join(", ", DependsOn) : "";
            return string.Join(' ', Args.Select(a => a.Value).Prepend(Command.Value));
        }
    }
}

public sealed record InputOption(string Label, string Value);

public sealed record InputDefinition(
    string Id,
    string Type,
    string? Description,
    string? Default,
    bool Password,
    IReadOnlyList<InputOption> Options);

public sealed record TaskFile(
    TaskSource Source,
    IReadOnlyList<TaskDefinition> Tasks,
    IReadOnlyDictionary<string, InputDefinition> Inputs,
    string? Error);

public sealed record TaskCatalog(IReadOnlyList<TaskFile> Files, string Signature)
{
    public IEnumerable<TaskDefinition> Tasks => Files.SelectMany(f => f.Tasks);

    public IEnumerable<TaskDefinition> VisibleTasks => Tasks.Where(t => !t.Hidden);

    public TaskFile FileFor(TaskDefinition task) => Files.First(f => f.Source == task.Source);
}
