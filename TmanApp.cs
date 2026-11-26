using Spectre.Console;

namespace Tman;

/// <summary>The interactive menu: lists tasks, reloads when tasks.json changes, and launches the chosen one.</summary>
public sealed class TmanApp(TaskFileLoader loader, ITaskLauncher launcher)
{
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(400);

    enum ItemKind { Task, Group, Refresh, Quit }

    sealed record MenuItem(ItemKind Kind, string Key, string Display, TaskDefinition? Task = null);

    sealed class KeyComparer : IEqualityComparer<MenuItem>
    {
        public static readonly KeyComparer Instance = new();
        public bool Equals(MenuItem? x, MenuItem? y) => x?.Key == y?.Key;
        public int GetHashCode(MenuItem obj) => obj.Key.GetHashCode();
    }

    static readonly MenuItem RefreshItem = new(ItemKind.Refresh, "action:refresh", "[deepskyblue1]↻[/] Refresh");
    static readonly MenuItem QuitItem = new(ItemKind.Quit, "action:quit", "[grey]✕ Quit[/]");

    string? _selectedKey;
    string? _status;

    public async Task RunAsync()
    {
        while (true)
        {
            var catalog = loader.Load();
            AnsiConsole.Clear();
            var headerLines = RenderHeader(catalog);

            var prompt = BuildMenu(catalog, headerLines);
            using var changed = new CancellationTokenSource();
            using var stopWatching = new CancellationTokenSource();
            var watcher = WatchAsync(catalog.Signature, changed, stopWatching.Token);

            MenuItem choice;
            try
            {
                choice = await prompt.ShowAsync(AnsiConsole.Console, changed.Token);
            }
            catch (OperationCanceledException) when (changed.IsCancellationRequested)
            {
                _status = $"[grey]↻ tasks.json changed, reloaded at {DateTime.Now:HH:mm:ss}[/]";
                continue;
            }
            finally
            {
                stopWatching.Cancel();
                await watcher;
            }

            switch (choice.Kind)
            {
                case ItemKind.Quit:
                    return;

                case ItemKind.Refresh:
                    _selectedKey = RefreshItem.Key;
                    _status = $"[grey]↻ Reloaded at {DateTime.Now:HH:mm:ss}[/]";
                    break;

                case ItemKind.Task when choice.Task is not null:
                    _selectedKey = choice.Key;
                    _status = Run(choice.Task, catalog);
                    break;
            }
        }
    }

    /// <summary>Polls the tasks.json files and cancels the menu when one of them changes.</summary>
    async Task WatchAsync(string signature, CancellationTokenSource changed, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(PollInterval, stop);
                if (loader.ComputeSignature() != signature)
                {
                    // Let an editor finish writing before the reload reads the file.
                    await Task.Delay(100, stop);
                    changed.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    string Run(TaskDefinition task, TaskCatalog catalog)
    {
        var result = RunTask(task, catalog, launcher);
        return result.Ok
            ? $"[green]▶[/] {Markup.Escape(result.Message)}"
            : $"[red]✗ {Markup.Escape(result.Message)}[/]";
    }

    /// <summary>Resolves a task (asking for any inputs), renders its script and hands it to the launcher.</summary>
    public static LaunchResult RunTask(TaskDefinition task, TaskCatalog catalog, ITaskLauncher launcher)
    {
        try
        {
            var askedForInput = false;
            var resolver = new TaskResolver(catalog, input =>
            {
                if (!askedForInput)
                {
                    AnsiConsole.MarkupLine($"[bold]{Markup.Escape(task.Label)}[/] [grey]needs some input[/]");
                    askedForInput = true;
                }
                return Inputs.Ask(input);
            });

            var plan = resolver.Resolve(task);
            var script = TaskScript.Build(task.Label, plan, launcher.ClosePrompt(task));
            return launcher.Launch(task, script);
        }
        catch (TaskResolveException ex)
        {
            return new LaunchResult(false, ex.Message, Ran: false);
        }
        catch (OperationCanceledException)
        {
            return new LaunchResult(false, $"Cancelled {task.Label}", Ran: false);
        }
    }

    /// <summary>Writes the header and returns how many lines it took, so the menu can size itself.</summary>
    int RenderHeader(TaskCatalog catalog)
    {
        var lines = 0;
        void Line(string markup)
        {
            AnsiConsole.MarkupLine(markup);
            lines++;
        }

        AnsiConsole.Write(new Rule("[bold deepskyblue1]tman[/]").LeftJustified().RuleStyle("grey35"));
        lines++;
        var directory = Pretty(loader.RootDirectory);
        var width = ConsoleSize().Width;
        if (directory.Length > width) directory = "…" + directory[^(width - 1)..];
        Line($"[grey]{Markup.Escape(directory)}[/]");

        if (catalog.Files.Count == 0)
        {
            var looked = string.Join(" or ", loader.Candidates.Select(c => Path.GetRelativePath(loader.RootDirectory, c)));
            Line($"[yellow]No tasks.json here yet.[/] [grey]Looking for {Markup.Escape(looked)}.[/]");
        }

        foreach (var file in catalog.Files)
        {
            var path = Markup.Escape(Path.GetRelativePath(loader.RootDirectory, file.Source.FilePath));
            if (file.Error is not null)
            {
                Line($"[red]✗[/] {path} [red]{Markup.Escape(file.Error)}[/]");
            }
            else
            {
                var count = file.Tasks.Count(t => !t.Hidden);
                Line($"[green]●[/] {path} [grey]· {count} task{(count == 1 ? "" : "s")}[/]");
            }
        }

        Line($"[grey]Tasks open in {launcher.Description} · watching for changes[/]");
        if (_status is not null) Line(_status);
        AnsiConsole.WriteLine();
        return lines + 1;
    }

    SelectionPrompt<MenuItem> BuildMenu(TaskCatalog catalog, int headerLines)
    {
        var tasks = catalog.VisibleTasks.ToList();
        var width = ConsoleSize().Width;

        var prompt = new SelectionPrompt<MenuItem>(KeyComparer.Instance)
            .Title(tasks.Count > 0 ? "[bold]Run a task[/]" : "[grey]No tasks to run[/]")
            // Room for the title, the search line and the "more" hint below the header.
            .PageSize(Math.Max(3, ConsoleSize().Height - headerLines - 4))
            .WrapAround()
            .EnableSearch()
            .SearchPlaceholderText("[grey](type to filter)[/]")
            .Mode(SelectionMode.Leaf)
            .HighlightStyle(new Style(Color.DeepSkyBlue1, decoration: Decoration.Bold))
            .MoreChoicesText("[grey](more tasks below)[/]")
            .UseConverter(item => item.Display);

        var items = new List<MenuItem>();

        // Several tasks.json files: one group per file. Otherwise group by kind (build, test) if any task has one.
        var groups = catalog.Files.Count(f => f.Tasks.Any(t => !t.Hidden)) > 1
            ? tasks.GroupBy(t => t.Source.DisplayPath).ToList()
            : tasks.Any(t => t.GroupKind is not null and not "none")
                ? tasks.GroupBy(GroupTitle).OrderBy(g => GroupOrder(g.Key)).ToList()
                : null;

        if (groups is null)
        {
            foreach (var task in tasks)
            {
                var item = TaskItem(task, width - 4);
                prompt.AddChoice(item);
                items.Add(item);
            }
        }
        else
        {
            foreach (var group in groups)
            {
                var header = new MenuItem(ItemKind.Group, $"group:{group.Key}", $"[bold grey70]{Markup.Escape(group.Key)}[/]");
                var children = group.Select(t => TaskItem(t, width - 6)).ToList();
                prompt.AddChoiceGroup(header, children);
                items.AddRange(children);
            }
        }

        prompt.AddChoice(RefreshItem);
        prompt.AddChoice(QuitItem);
        items.Add(RefreshItem);
        items.Add(QuitItem);

        // Return to the last task run; otherwise start on the default build task.
        var selected = items.FirstOrDefault(i => i.Key == _selectedKey)
            ?? items.FirstOrDefault(i => i.Task is { GroupKind: "build", IsDefaultInGroup: true })
            ?? items[0];
        prompt.DefaultValue(selected);

        return prompt;
    }

    /// <summary>One menu row: label, markers, and as much of the detail or command as fits on one line.</summary>
    static MenuItem TaskItem(TaskDefinition task, int width)
    {
        var markup = new System.Text.StringBuilder();
        var used = 0;
        void Add(string text, string? style = null)
        {
            markup.Append(style is null ? Markup.Escape(text) : $"[{style}]{Markup.Escape(text)}[/]");
            used += text.Length;
        }

        if (task.IsDefaultInGroup) Add("★ ", "yellow");
        Add(task.Label);
        if (task.IsBackground) Add(" ⟳", "grey50");
        if (task.Type is not ("shell" or "process") && !task.Label.StartsWith(task.Type + ":", StringComparison.Ordinal))
            Add($" {task.Type}", "grey50");

        var description = (task.Detail ?? task.RawCommandLine).ReplaceLineEndings(" ");
        var room = width - used - 2;
        if (description.Length > 0 && room >= 12)
            Add("  " + Truncate(description, room), "grey");

        return new MenuItem(ItemKind.Task, task.Key, markup.ToString(), task);
    }

    static string GroupTitle(TaskDefinition task) => task.GroupKind switch
    {
        null or "none" => "Other",
        var kind => char.ToUpperInvariant(kind[0]) + kind[1..],
    };

    static int GroupOrder(string title) => title switch
    {
        "Build" => 0,
        "Test" => 1,
        "Other" => 3,
        _ => 2,
    };

    static (int Width, int Height) ConsoleSize()
    {
        try
        {
            return (Math.Max(40, Console.WindowWidth), Math.Max(10, Console.WindowHeight));
        }
        catch (IOException)
        {
            return (80, 24);
        }
    }

    static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    static string Pretty(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(home, StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }
}

/// <summary>Asks for ${input:id} values the way VS Code's promptString and pickString inputs do.</summary>
public static class Inputs
{
    sealed record Choice(string Label, string Value, bool Cancel = false);

    public static string Ask(InputDefinition input)
    {
        var title = Markup.Escape(input.Description ?? input.Id);
        switch (input.Type)
        {
            case "promptString":
            {
                var prompt = new TextPrompt<string>(title).AllowEmpty();
                if (input.Default is not null) prompt.DefaultValue(input.Default);
                if (input.Password) prompt.Secret();
                return AnsiConsole.Prompt(prompt);
            }

            case "pickString" when input.Options.Count > 0:
            {
                var choices = input.Options.Select(o => new Choice(o.Label, o.Value)).ToList();
                var prompt = new SelectionPrompt<Choice>()
                    .Title(title)
                    .PageSize(Math.Max(3, Math.Min(choices.Count, 15)))
                    .UseConverter(c => c.Cancel
                        ? "[grey]Cancel[/]"
                        : c.Label == c.Value
                            ? Markup.Escape(c.Label)
                            : $"{Markup.Escape(c.Label)} [grey]{Markup.Escape(c.Value)}[/]")
                    .AddChoices(choices)
                    .AddCancelResult(new Choice("", "", Cancel: true));
                if (choices.FirstOrDefault(c => c.Value == input.Default) is { } preferred)
                    prompt.DefaultValue(preferred);
                if (choices.Count > 10) prompt.EnableSearch();

                var picked = AnsiConsole.Prompt(prompt);
                if (picked.Cancel) throw new OperationCanceledException();
                AnsiConsole.MarkupLine($"{title} [deepskyblue1]{Markup.Escape(picked.Label)}[/]");
                return picked.Value;
            }

            default:
                throw new TaskResolveException(
                    $"Input \"{input.Id}\" is a {input.Type} input; tman can only ask for promptString and pickString inputs.");
        }
    }
}
