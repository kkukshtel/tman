using Spectre.Console;
using Tman;

var options = CliOptions.Parse(args);
if (options.Error is not null)
{
    AnsiConsole.MarkupLine($"[red]{Markup.Escape(options.Error)}[/]");
    CliOptions.PrintHelp();
    return 2;
}

if (options.Help)
{
    CliOptions.PrintHelp();
    return 0;
}

Console.CancelKeyPress += (_, e) =>
{
    // While a task runs inline, Ctrl+C belongs to the task; tman stays alive.
    if (InlineLauncher.IsRunning)
    {
        e.Cancel = true;
        return;
    }
    AnsiConsole.Cursor.Show();
};

var loader = new TaskFileLoader(options.Path);

if (options.List)
{
    var catalog = loader.Load();
    foreach (var error in catalog.Files.Where(f => f.Error is not null))
        AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(error.Source.DisplayPath)}: {Markup.Escape(error.Error!)}[/]");

    var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey35)
        .AddColumns("[bold]Task[/]", "[bold]Type[/]", "[bold]Group[/]", "[bold]Command[/]", "[bold]File[/]");
    foreach (var task in catalog.VisibleTasks)
    {
        table.AddRow(
            Markup.Escape(task.Label) + (task.IsDefaultInGroup ? " [yellow]★[/]" : ""),
            Markup.Escape(task.HasCommand ? task.Type : "dependsOn"),
            Markup.Escape(task.GroupKind ?? ""),
            Markup.Escape(task.Detail ?? task.RawCommandLine),
            $"[grey]{Markup.Escape(task.Source.DisplayPath)}[/]");
    }
    AnsiConsole.Write(table);
    return catalog.Files.Any(f => f.Error is not null) ? 1 : 0;
}

ITaskLauncher launcher = options.Inline
    ? new InlineLauncher(waitForEnter: options.Run is null)
    : (ITaskLauncher?)RexLauncher.FromEnvironment(options.Focus, options.InteractiveShell)
      ?? new InlineLauncher(waitForEnter: options.Run is null);

if (options.Run is not null)
{
    var catalog = loader.Load();
    var task = catalog.Tasks.FirstOrDefault(t => t.Label == options.Run)
        ?? catalog.Tasks.FirstOrDefault(t => string.Equals(t.Label, options.Run, StringComparison.OrdinalIgnoreCase));
    if (task is null)
    {
        AnsiConsole.MarkupLine($"[red]No task named \"{Markup.Escape(options.Run)}\".[/] [grey]Run tman --list to see them.[/]");
        return 1;
    }

    var result = TmanApp.RunTask(task, catalog, launcher);
    if (launcher is InlineLauncher inline && result.Ran)
        return inline.LastExitCode;

    AnsiConsole.MarkupLine(result.Ok ? $"[green]▶[/] {Markup.Escape(result.Message)}" : $"[red]✗ {Markup.Escape(result.Message)}[/]");
    return result.Ok ? 0 : 1;
}

try
{
    await new TmanApp(loader, launcher).RunAsync();
}
finally
{
    AnsiConsole.Cursor.Show();
}
return 0;

sealed class CliOptions
{
    public string Path { get; private set; } = Environment.CurrentDirectory;
    public string? Run { get; private set; }
    public bool List { get; private set; }
    public bool Inline { get; private set; }
    public bool Focus { get; private set; } = true;
    public bool InteractiveShell { get; private set; } = true;
    public bool Help { get; private set; }
    public string? Error { get; private set; }

    public static CliOptions Parse(string[] args)
    {
        var options = new CliOptions();
        var pathSet = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    options.Help = true;
                    break;
                case "-l" or "--list":
                    options.List = true;
                    break;
                case "-r" or "--run":
                    if (i + 1 >= args.Length) return options.Fail($"{args[i]} needs a task label.");
                    options.Run = args[++i];
                    break;
                case "--inline":
                    options.Inline = true;
                    break;
                case "--no-focus":
                    options.Focus = false;
                    break;
                case "--no-rc":
                    options.InteractiveShell = false;
                    break;
                case var arg when arg.StartsWith('-'):
                    return options.Fail($"Unknown option {arg}.");
                case var arg:
                    if (pathSet) return options.Fail("Give at most one directory or tasks.json path.");
                    if (!Directory.Exists(arg) && !File.Exists(arg)) return options.Fail($"{arg} doesn't exist.");
                    options.Path = System.IO.Path.GetFullPath(arg);
                    pathSet = true;
                    break;
            }
        }
        return options;
    }

    CliOptions Fail(string message)
    {
        Error = message;
        return this;
    }

    public static void PrintHelp()
    {
        AnsiConsole.MarkupLine("""
            [bold]tman[/] [grey]— pick and run VS Code tasks.json tasks[/]

            [bold]Usage:[/] tman [[options]] [[path]]

              [deepskyblue1]path[/]              A directory (reads .vscode/tasks.json and tasks.json) or a tasks.json file.
                                Defaults to the current directory.
              [deepskyblue1]-r, --run[/] LABEL   Run one task and exit.
              [deepskyblue1]-l, --list[/]        List the tasks and exit.
              [deepskyblue1]--inline[/]          Run tasks in this terminal instead of Rex floating panes.
              [deepskyblue1]--no-focus[/]        Keep focus on tman when a floating pane opens.
              [deepskyblue1]--no-rc[/]           Don't read ~/.zshrc (or your shell's rc file) in task panes.
              [deepskyblue1]-h, --help[/]        Show this help.

            Inside Rex, each task opens in a floating pane in tman's tab and tman keeps running.
            The menu reloads by itself when a tasks.json file changes; Refresh reloads on demand.
            """);
    }
}
