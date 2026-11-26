using System.Text.RegularExpressions;

namespace Tman;

public sealed class TaskResolveException(string message) : Exception(message);

/// <summary>What to run: a single process, or dependencies composed in sequence or in parallel.</summary>
public abstract record PlanNode;

public sealed record StepNode(
    string Label,
    IReadOnlyList<string> Argv,
    string Cwd,
    IReadOnlyDictionary<string, string> Env,
    string Display) : PlanNode;

public sealed record SequenceNode(IReadOnlyList<PlanNode> Children) : PlanNode;

public sealed record ParallelNode(IReadOnlyList<PlanNode> Children) : PlanNode;

/// <summary>An isBackground dependency (a watcher, a dev server): started, but not waited for.</summary>
public sealed record BackgroundNode(PlanNode Inner) : PlanNode;

/// <summary>
/// Turns a task into a run plan: follows dependsOn, expands ${variables} and asks for ${input:...} values.
/// </summary>
public sealed partial class TaskResolver(TaskCatalog catalog, Func<InputDefinition, string> askInput)
{
    readonly Dictionary<(string File, string Id), string> _inputs = new();
    readonly string _startupCwd = Environment.CurrentDirectory;

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex VariablePattern();

    public PlanNode Resolve(TaskDefinition task) => Resolve(task, []);

    PlanNode Resolve(TaskDefinition task, List<TaskDefinition> chain)
    {
        if (chain.Any(c => c.Key == task.Key))
        {
            var cycle = string.Join(" → ", chain.Select(c => c.Label).Append(task.Label));
            throw new TaskResolveException($"Circular dependsOn: {cycle}");
        }

        chain.Add(task);
        var dependencies = new List<PlanNode>();
        foreach (var reference in task.DependsOn)
        {
            var dependency = Find(reference, task);
            var node = Resolve(dependency, chain);
            dependencies.Add(dependency.IsBackground ? new BackgroundNode(node) : node);
        }
        chain.RemoveAt(chain.Count - 1);

        var parts = new List<PlanNode>();
        if (dependencies.Count == 1)
            parts.Add(dependencies[0]);
        else if (dependencies.Count > 1)
            parts.Add(task.DependsSequential ? new SequenceNode(dependencies) : new ParallelNode(dependencies));

        if (task.HasCommand)
            parts.Add(BuildStep(task));

        return parts.Count switch
        {
            0 => throw new TaskResolveException($"\"{task.Label}\" has nothing to run: no command and no dependsOn."),
            1 => parts[0],
            _ => new SequenceNode(parts),
        };
    }

    TaskDefinition Find(TaskReference reference, TaskDefinition from)
    {
        bool Matches(TaskDefinition t) => reference.Label is not null
            ? t.Label == reference.Label
            : (reference.Type is not null || reference.Script is not null)
              && (reference.Type is null || t.Type == reference.Type)
              && (reference.Script is null || t.NpmScript == reference.Script);

        // Prefer a task from the same file, as VS Code scopes dependsOn to the workspace folder.
        return catalog.Tasks.FirstOrDefault(t => t.Source == from.Source && Matches(t))
            ?? catalog.Tasks.FirstOrDefault(Matches)
            ?? throw new TaskResolveException($"\"{from.Label}\" depends on \"{reference}\", which isn't defined.");
    }

    StepNode BuildStep(TaskDefinition task)
    {
        var workspace = task.Source.WorkspaceFolder;
        string X(string value) => Expand(value, task);

        var cwd = task.Cwd is { } dir ? Path.GetFullPath(X(dir), workspace) : workspace;
        var env = task.Env.ToDictionary(kv => kv.Key, kv => X(kv.Value));

        switch (task.Type)
        {
            case "npm":
            {
                var script = X(task.NpmScript!);
                var packageDir = task.NpmPath is { } p ? Path.GetFullPath(X(p), workspace) : cwd;
                var manager = PackageManagerFor(packageDir, workspace);
                string[] argv = script == "install" ? [manager, "install"] : [manager, "run", script];
                return new StepNode(task.Label, argv, packageDir, env, string.Join(' ', argv));
            }

            case "shell":
            {
                var line = ShellQuoting.Apply(X(task.Command!.Value), task.Command.Quoting, isCommand: true);
                foreach (var arg in task.Args)
                    line += " " + ShellQuoting.Apply(X(arg.Value), arg.Quoting, isCommand: false);

                var shell = task.ShellExecutable is { } exe ? X(exe) : DefaultShell();
                var shellArgs = task.ShellArgs?.Select(X).ToList() ?? DefaultShellArgs(shell);
                return new StepNode(task.Label, [shell, .. shellArgs, line], cwd, env, line);
            }

            default:
            {
                // "process", plus extension-provided types (cppbuild, etc.) that carry a command and args.
                string[] argv = [X(task.Command!.Value), .. task.Args.Select(a => X(a.Value))];
                return new StepNode(task.Label, argv, cwd, env, string.Join(' ', argv.Select(ShellQuoting.ForDisplay)));
            }
        }
    }

    string Expand(string value, TaskDefinition task) =>
        VariablePattern().Replace(value, match => Lookup(match.Groups[1].Value, task));

    string Lookup(string name, TaskDefinition task)
    {
        var workspace = task.Source.WorkspaceFolder;
        var colon = name.IndexOf(':');
        var (kind, argument) = colon < 0 ? (name, "") : (name[..colon], name[(colon + 1)..]);

        return kind switch
        {
            "workspaceFolder" or "workspaceRoot" => workspace,
            "workspaceFolderBasename" => Path.GetFileName(workspace),
            "cwd" => _startupCwd,
            "userHome" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "pathSeparator" or "/" => Path.DirectorySeparatorChar.ToString(),
            "env" => Environment.GetEnvironmentVariable(argument) ?? "",
            "input" => Input(argument, task),
            _ => throw new TaskResolveException(
                $"\"{task.Label}\" uses ${{{name}}}, which needs the VS Code editor and isn't available here."),
        };
    }

    string Input(string id, TaskDefinition task)
    {
        var file = catalog.FileFor(task);
        if (!file.Inputs.TryGetValue(id, out var input))
            throw new TaskResolveException($"\"{task.Label}\" uses ${{input:{id}}}, but no input has that id.");

        // Ask once per run, even when several tasks in the plan use the same input.
        var key = (file.Source.FilePath, id);
        if (!_inputs.TryGetValue(key, out var value))
            _inputs[key] = value = askInput(input);
        return value;
    }

    /// <summary>Matches VS Code's "npm.packageManager": "auto", which goes by the lock file.</summary>
    static string PackageManagerFor(params string[] dirs)
    {
        foreach (var dir in dirs.Distinct())
        {
            if (File.Exists(Path.Combine(dir, "pnpm-lock.yaml"))) return "pnpm";
            if (File.Exists(Path.Combine(dir, "yarn.lock"))) return "yarn";
            if (File.Exists(Path.Combine(dir, "bun.lock")) || File.Exists(Path.Combine(dir, "bun.lockb"))) return "bun";
            if (File.Exists(Path.Combine(dir, "package-lock.json"))) return "npm";
        }
        return "npm";
    }

    static string DefaultShell() =>
        Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } shell ? shell : "/bin/sh";

    static List<string> DefaultShellArgs(string shell) =>
        Path.GetFileNameWithoutExtension(shell).ToLowerInvariant() switch
        {
            "pwsh" or "powershell" => ["-Command"],
            "cmd" => ["/d", "/c"],
            _ => ["-c"],
        };
}

public static partial class ShellQuoting
{
    [GeneratedRegex(@"([\s'""\\$`!&|;<>()*?\[\]#~{}^])")]
    private static partial Regex EscapeChars();

    [GeneratedRegex(@"([""\\`])")]
    private static partial Regex WeakEscapeChars();

    public static string Strong(string value) => "'" + value.Replace("'", @"'\''") + "'";

    /// <summary>
    /// Quotes a shell-task argument. Plain strings are left alone unless they contain whitespace, so
    /// "$HOME/foo" and "*.cs" still expand. The command itself is never quoted unless asked for.
    /// </summary>
    public static string Apply(string value, string? quoting, bool isCommand) => quoting switch
    {
        "strong" => Strong(value),
        "weak" => "\"" + WeakEscapeChars().Replace(value, @"\$1") + "\"",
        "escape" => EscapeChars().Replace(value, @"\$1"),
        _ when !isCommand && NeedsQuotes(value) => Strong(value),
        _ => value,
    };

    public static string ForDisplay(string value) =>
        value.Length == 0 || EscapeChars().IsMatch(value) ? Strong(value) : value;

    static bool NeedsQuotes(string value) =>
        value.Length == 0 || (value.Any(char.IsWhiteSpace) && !IsQuoted(value));

    static bool IsQuoted(string value) =>
        value.Length >= 2 && value[0] is '\'' or '"' && value[^1] == value[0];
}
