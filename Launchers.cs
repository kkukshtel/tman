using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json.Nodes;
using Spectre.Console;

namespace Tman;

/// <summary>Ran is false when the task never started, for example because a variable couldn't be resolved.</summary>
public sealed record LaunchResult(bool Ok, string Message, bool Ran = true);

public interface ITaskLauncher
{
    /// <summary>Where tasks run, for the header ("Rex floating panes").</summary>
    string Description { get; }

    /// <summary>The line shown after a task ends, or null to close straight away.</summary>
    string? ClosePrompt(TaskDefinition task);

    LaunchResult Launch(TaskDefinition task, string script);
}

/// <summary>
/// Opens each task in a new floating layer of the Rex window that tman runs in, so tman keeps running.
/// </summary>
public sealed class RexLauncher(string anchorBlock, bool focus, bool interactiveShell) : ITaskLauncher
{
    const string TerminalFlavor = "com.superlogical.terminal.shell";
    int _launches;

    public static RexLauncher? FromEnvironment(bool focus, bool interactiveShell) =>
        Environment.GetEnvironmentVariable("REX_BLOCK") is { Length: > 0 } block
            ? new RexLauncher(block, focus, interactiveShell)
            : null;

    public string Description => "Rex floating panes";

    public string? ClosePrompt(TaskDefinition task) =>
        task.CloseOnExit ? null : "Press Enter to close this pane…";

    public LaunchResult Launch(TaskDefinition task, string script)
    {
        try
        {
            var windowId = WindowId();

            // Cascade successive panes so a new one doesn't hide the last one exactly.
            var offset = _launches++ % 5 * 0.03;
            var payload = new JsonObject
            {
                ["window_id"] = windowId,
                ["bounds"] = new JsonArray(0.06 + offset, 0.06 + offset, 0.8, 0.8),
                ["focus"] = focus,
                ["layout"] = new JsonObject
                {
                    ["block"] = new JsonObject
                    {
                        ["flavor"] = TerminalFlavor,
                        ["label"] = task.Label,
                        ["options"] = new JsonObject
                        {
                            ["command"] = new JsonArray("/bin/sh", "-c", script, "tman"),
                            ["cwd"] = task.Source.WorkspaceFolder,
                            // Read ~/.zshrc and friends so tasks see the same PATH as the user's terminals.
                            ["interactive"] = interactiveShell,
                        },
                    },
                },
            };

            var (code, stdout, stderr) = Rex(payload.ToJsonString(),
                "api", "call", "-s", anchorBlock, "session.new_layer", "-");
            if (code != 0)
                return new LaunchResult(false, $"rex couldn't open a floating pane: {FirstLine(stderr, stdout)}");

            return new LaunchResult(true, $"Started {task.Label} in a floating pane");
        }
        catch (Win32Exception)
        {
            return new LaunchResult(false, "Couldn't run the rex command. Is it on your PATH? (Or pass --inline.)");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
        {
            return new LaunchResult(false, ex.Message);
        }
    }

    /// <summary>Looked up for every launch, because tman's pane can be moved to another tab.</summary>
    string WindowId()
    {
        var (code, stdout, stderr) = Rex(null, "block", "inspect", anchorBlock, "--json");
        if (code != 0)
            throw new InvalidOperationException($"rex couldn't find tman's pane: {FirstLine(stderr, stdout)}");

        return JsonNode.Parse(stdout)?["block"]?["window_id"]?.GetValue<string>()
            ?? throw new InvalidOperationException("rex didn't report the window tman is in.");
    }

    static (int Code, string Stdout, string Stderr) Rex(string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo("rex")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        if (stdin is not null) process.StandardInput.Write(stdin);
        process.StandardInput.Close();

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr);
    }

    static string FirstLine(params string[] texts) =>
        texts.SelectMany(t => t.Split('\n')).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "unknown error";
}

/// <summary>Fallback outside Rex: runs the task in tman's own terminal, then returns to the menu.</summary>
public sealed class InlineLauncher(bool waitForEnter) : ITaskLauncher
{
    static volatile bool s_running;

    /// <summary>True while a task owns the terminal, so tman ignores Ctrl+C and lets the task handle it.</summary>
    public static bool IsRunning => s_running;

    public string Description => "this terminal";

    public string? ClosePrompt(TaskDefinition task) =>
        waitForEnter && !task.CloseOnExit ? "Press Enter to return to tman…" : null;

    public LaunchResult Launch(TaskDefinition task, string script)
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            WorkingDirectory = task.Source.WorkspaceFolder,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("tman");

        AnsiConsole.Clear();
        AnsiConsole.Cursor.Show();
        s_running = true;
        try
        {
            using var process = Process.Start(psi)!;
            process.WaitForExit();
            LastExitCode = process.ExitCode;
            return process.ExitCode == 0
                ? new LaunchResult(true, $"{task.Label} finished")
                : new LaunchResult(false, $"{task.Label} exited with code {process.ExitCode}");
        }
        catch (Win32Exception ex)
        {
            LastExitCode = 127;
            return new LaunchResult(false, ex.Message);
        }
        finally
        {
            s_running = false;
        }
    }

    public int LastExitCode { get; private set; }
}
