using System.Text;

namespace Tman;

/// <summary>
/// Renders a run plan as a POSIX sh script. The script prints a banner for each step, runs the plan,
/// reports the exit code and (unless told to close) waits for Enter so the output stays readable.
/// </summary>
public static class TaskScript
{
    // Kills a process and everything below it. Children are listed before the parent dies, so a loop
    // in the parent can't start new ones, and orphans can't escape by being reparented.
    const string KillTree =
        """__tman_killtree() { __k=$(pgrep -P "$1" 2>/dev/null); kill -TERM "$1" 2>/dev/null; for __c in $__k; do __tman_killtree "$__c"; done; }""";

    const string RecordBackground = "echo $! >> \"$__tman_bg\"";

    public static string Build(string title, PlanNode plan, string? closePrompt)
    {
        var reportSteps = CountSteps(plan) > 1;
        var hasBackground = Any(plan, n => n is BackgroundNode);
        var hasParallel = Any(plan, n => n is ParallelNode);
        var sb = new StringBuilder();

        sb.AppendLine("""__tman_fail() { printf '\033[31m✗ %s exited with code %s\033[0m\n' "$1" "$2"; return "$2"; }""");
        if (hasBackground || hasParallel) sb.AppendLine(KillTree);
        // Background dependencies (watchers, servers) are recorded so they can be stopped at the end.
        if (hasBackground) sb.AppendLine("""__tman_bg=$(mktemp "${TMPDIR:-/tmp}/tman.XXXXXX")""");

        // A trap (not an ignore) keeps this wrapper alive through Ctrl+C while the task itself still gets
        // the default SIGINT behavior, because subshells reset caught signals.
        sb.AppendLine("trap : INT");
        sb.AppendLine(Statement(plan, reportSteps));
        sb.AppendLine("code=$?");
        sb.AppendLine($$"""
            if [ "$code" -eq 0 ]; then
              printf '\n\033[1;32m✓ %s finished\033[0m\n' {{Q(title)}}
            else
              printf '\n\033[1;31m✗ %s exited with code %s\033[0m\n' {{Q(title)}} "$code"
            fi
            """);

        if (closePrompt is not null)
        {
            if (hasBackground)
                sb.AppendLine("""printf '\033[2mBackground tasks keep running until you continue.\033[0m\n'""");
            sb.AppendLine($"printf '\\033[2m%s\\033[0m' {Q(closePrompt)}");
            sb.AppendLine("read -r __tman_reply");
        }

        if (hasBackground)
        {
            sb.AppendLine("""while read -r __p; do __tman_killtree "$__p"; done < "$__tman_bg" """);
            sb.AppendLine("""rm -f "$__tman_bg" """);
        }

        sb.AppendLine("""exit "$code" """);
        return sb.ToString();
    }

    static string Statement(PlanNode node, bool reportSteps) => node switch
    {
        BackgroundNode b => $"{Node(b.Inner, reportSteps)} & {RecordBackground}",
        _ => Node(node, reportSteps),
    };

    static string Node(PlanNode node, bool reportSteps) => node switch
    {
        StepNode s => Step(s, reportSteps),
        SequenceNode q => Sequence(q, reportSteps),
        ParallelNode p => Parallel(p),
        BackgroundNode b => Node(b.Inner, reportSteps),
        _ => throw new ArgumentOutOfRangeException(nameof(node)),
    };

    static string Step(StepNode step, bool reportFailure)
    {
        var exec = new StringBuilder("exec ");
        if (step.Env.Count > 0)
        {
            exec.Append("env ");
            foreach (var (key, value) in step.Env) exec.Append(Q($"{key}={value}")).Append(' ');
        }
        exec.AppendJoin(' ', step.Argv.Select(Q));

        var block = Block(
        [
            $"cd -- {Q(step.Cwd)} || exit 1",
            $"printf '\\033[1;36m▶ %s\\033[0m\\n\\033[2m  %s\\033[0m\\n\\n' {Q(step.Label)} {Q(step.Display)}",
            exec.ToString(),
        ]);

        return reportFailure ? $"{block} || __tman_fail {Q(step.Label)} \"$?\"" : block;
    }

    static string Sequence(SequenceNode sequence, bool reportSteps) => Block(sequence.Children.Select(child =>
        child is BackgroundNode b
            ? $"{Node(b.Inner, reportSteps)} & {RecordBackground}"
            : Node(child, reportSteps) + " || exit \"$?\""));

    /// <summary>
    /// Starts each child in the background and waits for the ones that aren't background tasks. Background
    /// jobs in a non-interactive shell ignore SIGINT, so Ctrl+C stops them with SIGTERM instead.
    /// </summary>
    static string Parallel(ParallelNode parallel)
    {
        var lines = new List<string>
        {
            "__s=0",
            "__pids=",
            """trap 'for __x in $__pids; do __tman_killtree "$__x"; done; exit 130' INT""",
        };
        var waits = new List<string>();

        for (var i = 0; i < parallel.Children.Count; i++)
        {
            var child = parallel.Children[i];
            var inner = child is BackgroundNode b ? b.Inner : child;
            var launch = $"{Node(inner, reportSteps: false)} & __p{i}=$!; __pids=\"$__pids $__p{i}\"";
            if (child is BackgroundNode)
            {
                lines.Add($"{launch}; {RecordBackground}");
            }
            else
            {
                lines.Add(launch);
                waits.Add($"wait \"$__p{i}\" || {{ __s=$?; __tman_fail {Q(LabelOf(inner))} \"$__s\"; }}");
            }
        }

        lines.AddRange(waits);
        lines.Add("exit \"$__s\"");
        return Block(lines);
    }

    static string LabelOf(PlanNode node) => node switch
    {
        StepNode s => s.Label,
        SequenceNode q => LabelOf(q.Children[^1]),
        BackgroundNode b => LabelOf(b.Inner),
        _ => "parallel tasks",
    };

    static int CountSteps(PlanNode node) => node switch
    {
        StepNode => 1,
        SequenceNode q => q.Children.Sum(CountSteps),
        ParallelNode p => p.Children.Sum(CountSteps),
        BackgroundNode b => CountSteps(b.Inner),
        _ => 0,
    };

    static bool Any(PlanNode node, Func<PlanNode, bool> predicate) => predicate(node) || node switch
    {
        SequenceNode q => q.Children.Any(c => Any(c, predicate)),
        ParallelNode p => p.Children.Any(c => Any(c, predicate)),
        BackgroundNode b => Any(b.Inner, predicate),
        _ => false,
    };

    // No indentation: a quoted value can span lines, and indenting it would change the value.
    static string Block(IEnumerable<string> lines) => $"(\n{string.Join('\n', lines)}\n)";

    /// <summary>Single-quotes a value for sh, so nothing inside it is interpreted.</summary>
    static string Q(string value) => ShellQuoting.Strong(value);
}
