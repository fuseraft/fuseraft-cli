using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace fuseraft.Orchestration.Validation;

/// <summary>Whether a command's exit status shows a failure of the work in it.</summary>
public enum ShellVerdictKind
{
    /// <summary>Every failure of a command it runs reaches its exit status (or it runs nothing whose failure matters).</summary>
    Safe,
    /// <summary>Some failure can end in exit 0, or it can exit 0 without running its commands.</summary>
    Unsafe,
    /// <summary>What it does to its status can't be worked out from its text: eval of a built string, a trap that can exit, syntax fuseraft doesn't read.</summary>
    Indeterminate,
}

/// <summary>A verdict and, unless it is <see cref="ShellVerdictKind.Safe"/>, why.</summary>
public sealed record ShellVerdict(ShellVerdictKind Kind, string? Reason)
{
    /// <summary>The safe verdict.</summary>
    public static readonly ShellVerdict Safe = new(ShellVerdictKind.Safe, null);
}

/// <summary>Reads a bash command by bash's rules, failing one program at a time, to tell whether a failure can end in exit 0 (see docs/validators.md).</summary>
public static class ShellExitStatus
{
    /// <summary>Classifies <paramref name="command"/> (a command, or a script's body).</summary>
    public static ShellVerdict Classify(string command)
    {
        if (Verdicts.TryGetValue(command, out var known)) return known;
        ShellVerdict verdict;
        try
        {
            var analysis = new Analysis();
            verdict = analysis.Run(analysis.Parse(command, nested: false));
        }
        catch (Indeterminate e) { verdict = new(ShellVerdictKind.Indeterminate, e.Message); }
        if (Verdicts.Count >= 1024) Verdicts.Clear();
        Verdicts[command] = verdict;
        return verdict;
    }

    // Gates read the same commands on every check; a verdict depends on nothing but the text.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ShellVerdict> Verdicts = new(StringComparer.Ordinal);

    /// <summary>Why <paramref name="command"/>'s exit status can't be relied on to show a failure, or null when it can.</summary>
    public static string? Masking(string command) => Classify(command).Reason;

    private sealed class Indeterminate(string reason) : Exception(reason);

    // Commands taken to succeed: builtins that set things up, and utilities that report or move data.
    private static readonly HashSet<string> Succeeding =
    [
        "echo", "printf", "cd", "pushd", "popd", "export", "local", "declare", "typeset", "readonly", "unset", "shift",
        "umask", "alias", "unalias", "hash", "mkdir", "touch", "rm", "cp", "mv", "ln", "chmod", "chown", "sleep", "cat",
        "tee", "tail", "head", "sort", "uniq", "wc", "cut", "tr", "sed", "awk", "gawk", "less", "more", "column", "fold",
        "nl", "dirname", "basename", "pwd", "realpath", "readlink", "date", "nproc", "uname", "mktemp", "ls", "find",
        "seq", "id", "hostname", "whoami", "printenv", "true", ":", "jobs", "disown", "ulimit", "getopts", "kill",
    ];

    // Commands whose status is a yes-or-no answer either way.
    private static readonly HashSet<string> Tests = ["test", "[", "[[", "((", "let", "grep", "egrep", "fgrep", "rg", "read", "which", "type", "expr"];

    private static readonly HashSet<string> Shells = ["bash", "sh", "dash", "zsh", "ksh"];

    // Syntax.

    private enum SubstKind { Command, ProcessIn, ProcessOut }
    private sealed record Subst(SubstKind Kind, string Body);
    private sealed record Word(string Raw, string Value, bool Expands, bool Globs, List<Subst> Substs)
    {
        public bool Literal => !Expands && !Globs;
    }

    private abstract class Node(string text) { public string Text { get; } = text; }
    private sealed class Simple(string text, int id, bool repeatable, List<(string Name, Word Value)> assigns, List<Word> words, List<Subst> redirectSubsts) : Node(text)
    {
        public int Id { get; } = id;
        public bool Repeatable { get; } = repeatable;
        public List<(string Name, Word Value)> Assigns { get; } = assigns;
        public List<Word> Words { get; } = words;
        public List<Subst> RedirectSubsts { get; } = redirectSubsts;
    }
    private sealed class Group(string text, List<Statement> body, bool subshell) : Node(text)
    {
        public List<Statement> Body { get; } = body;
        public bool Subshell { get; } = subshell;
    }
    private sealed class If(string text, List<(List<Statement> Condition, List<Statement> Body)> clauses, List<Statement>? otherwise) : Node(text)
    {
        public List<(List<Statement> Condition, List<Statement> Body)> Clauses { get; } = clauses;
        public List<Statement>? Else { get; } = otherwise;
    }
    private sealed class Loop(string text, string keyword, List<Statement>? condition, List<Word>? items, List<Statement> body) : Node(text)
    {
        public string Keyword { get; } = keyword;
        public List<Statement>? Condition { get; } = condition;
        public List<Word>? Items { get; } = items;
        public List<Statement> Body { get; } = body;
    }
    private sealed class Case(string text, Word subject, List<(List<Word> Patterns, List<Statement> Body, string End)> arms) : Node(text)
    {
        public Word Subject { get; } = subject;
        public List<(List<Word> Patterns, List<Statement> Body, string End)> Arms { get; } = arms;
    }
    private sealed class FuncDef(string text, string name, Node body) : Node(text)
    {
        public string Name { get; } = name;
        public Node Body { get; } = body;
    }
    private sealed class Redirected(string text, Node inner, List<Subst> substs) : Node(text)
    {
        public Node Inner { get; } = inner;
        public List<Subst> Substs { get; } = substs;
    }
    private sealed record Pipeline(string Text, bool Negated, List<Node> Commands);
    private sealed record AndOr(List<Pipeline> Items, List<string> Ops);
    private sealed record Statement(string Text, AndOr AndOr, bool Background);

    // Symbolic run.

    private sealed record Job(int Status, bool Ran, bool FaultLive, string Text, bool Collected, bool Blind = false, bool Foreign = false);

    private sealed record St
    {
        public int Status { get; init; }
        public bool Exempt { get; init; }
        public bool Exited { get; init; }
        public bool Returned { get; init; }
        public int LoopCtl { get; init; }
        public bool ErrExit { get; init; }
        public bool PipeFail { get; init; }
        public bool InheritErrExit { get; init; }
        public ImmutableDictionary<string, Node> Funcs { get; init; } = ImmutableDictionary<string, Node>.Empty;
        public ImmutableDictionary<string, int> Vars { get; init; } = ImmutableDictionary<string, int>.Empty;
        public ImmutableDictionary<string, int> Pids { get; init; } = ImmutableDictionary<string, int>.Empty;
        public ImmutableList<Job> Jobs { get; init; } = [];
        public int LastBang { get; init; } = -1;
        public ImmutableList<int> PipeStatus { get; init; } = [];
        public int TargetTimes { get; init; }
        public bool FaultHit { get; init; }
        public bool FaultLive { get; init; }
        public string? Lost { get; init; }
        public bool Ran { get; init; }
        public string? Skipped { get; init; }
        public bool Stopped => Exited || Returned || LoopCtl != 0;

        public St WithStatus(int status) => this with { Status = status, Exempt = false, FaultLive = status != 0 && FaultLive };
    }

    // Two states that go on the same way: everything but the reasons recorded for the path so far.
    private sealed class SameState : IEqualityComparer<St>
    {
        public static readonly SameState Instance = new();

        public bool Equals(St? a, St? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null &&
            a.Status == b.Status && a.Exempt == b.Exempt && a.Exited == b.Exited && a.Returned == b.Returned &&
            a.LoopCtl == b.LoopCtl && a.ErrExit == b.ErrExit && a.PipeFail == b.PipeFail && a.InheritErrExit == b.InheritErrExit &&
            a.FaultHit == b.FaultHit && a.FaultLive == b.FaultLive && a.Ran == b.Ran && a.TargetTimes == b.TargetTimes &&
            a.LastBang == b.LastBang && a.Jobs.SequenceEqual(b.Jobs) && a.PipeStatus.SequenceEqual(b.PipeStatus) &&
            Same(a.Vars, b.Vars, (x, y) => x == y) && Same(a.Pids, b.Pids, (x, y) => x == y) &&
            Same(a.Funcs, b.Funcs, ReferenceEquals);

        private static bool Same<T>(ImmutableDictionary<string, T> a, ImmutableDictionary<string, T> b, Func<T, T, bool> same) =>
            a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && same(p.Value, v));

        public int GetHashCode(St s) => HashCode.Combine(
            HashCode.Combine(s.Status, s.Exempt, s.Exited, s.Returned, s.LoopCtl, s.ErrExit, s.PipeFail, s.InheritErrExit),
            HashCode.Combine(s.FaultHit, s.FaultLive, s.Ran, s.TargetTimes, s.LastBang, s.Jobs.Count, s.Funcs.Count),
            s.Vars.Aggregate(0, (h, p) => h ^ HashCode.Combine(p.Key, p.Value)),
            s.Pids.Aggregate(0, (h, p) => h ^ HashCode.Combine(p.Key, p.Value)));
    }

    private sealed record Ctx(bool Suppressed, string? SuppressedBy, bool Counted, int Depth, bool InFunction, string? NoInherit,
        string? Uncounted = null, bool Guard = false)
    {
        public static readonly Ctx Top = new(false, null, true, 0, false, null);
        public Ctx Suppress(string by) => Suppressed ? this : this with { Suppressed = true, SuppressedBy = by };
    }

    private sealed class Analysis
    {
        private const int MaxStates = 4096;
        private int _nextId;
        private readonly Dictionary<(string, bool), List<Statement>> _parsed = [];
        private readonly Dictionary<int, (string Text, bool Repeatable)> _seen = [];
        private bool _testsAreTheCheck;
        private (int Id, int Time, string Text)? _target;

        // Text run from inside the command (a substitution, eval, a shell's -c) can run more than once; so can a loop's or
        // a function's body.
        public List<Statement> Parse(string text, bool nested = true)
        {
            if (_parsed.TryGetValue((text, nested), out var cached)) return cached;
            List<Statement> list;
            try
            {
                var parser = new Parser(Lexer.Lex(text), () => _nextId++, nested);
                list = parser.ParseList([]);
                if (!parser.AtEnd) throw new FormatException(parser.Rest);
            }
            catch (FormatException e)
            {
                throw new Indeterminate(e.Message.Length > 0 && e.Message.Length < 60
                    ? $"fuseraft can't read its shell syntax near `{e.Message}`"
                    : "fuseraft can't read its shell syntax");
            }
            _parsed[(text, nested)] = list;
            return list;
        }

        public ShellVerdict Run(List<Statement> program)
        {
            _target = null;
            var names = new List<string>();
            CollectCommands(program, names, 0);
            _testsAreTheCheck = names.Count == 0;
            var baseline = EvalList(program, new St(), Ctx.Top);
            if (names.Count > 0 && baseline.FirstOrDefault(s => s.Status == 0 && !s.Ran) is { } idle)
                return new(ShellVerdictKind.Unsafe, IdleReason(idle, names[0]));

            foreach (var (id, (text, repeatable)) in _seen.OrderBy(p => p.Key))
            {
                for (var time = 1; time <= (repeatable ? 2 : 1); time++)
                {
                    _target = (id, time, text);
                    var failed = EvalList(program, new St(), Ctx.Top).FirstOrDefault(s => s.FaultHit && s.Status == 0);
                    if (failed is not null)
                        return new(ShellVerdictKind.Unsafe, failed.Lost ?? BackgroundLoss(failed) ?? $"a failure of `{text}` can end in exit 0");
                }
            }
            return ShellVerdict.Safe;
        }

        // Why a run that exits 0 counted nothing it ran: a job nobody waited for, or one waited for blind, or a skip.
        private static string IdleReason(St idle, string name) =>
            idle.Jobs.FirstOrDefault(j => j.Ran && j.Blind) is { } blind
                ? $"`wait` with no job named exits 0 whatever `{blind.Text} &` returned (use `wait $!`)"
            : idle.Jobs.FirstOrDefault(j => j.Ran && !j.Collected) is { } job
                ? $"`{job.Text} &` runs in the background and nothing collects its status (add `wait $!`, or start it with shell_run_background and check it separately)"
            : $"it can exit 0 without running `{name}`" + (idle.Skipped is { } why ? $": {why}" : "");

        private static string? BackgroundLoss(St s) =>
            s.Jobs.FirstOrDefault(j => j.FaultLive && !j.Collected) is { } job
                ? $"`{job.Text} &` runs in the background and nothing collects its status (add `wait $!`, or start it with shell_run_background and check it separately)"
                : null;

        private string FaultText => _target?.Text ?? "the command";

        // Commands it names that would be checked: what "runs nothing" is measured against.
        private void CollectCommands(List<Statement> list, List<string> names, int depth)
        {
            if (depth > 4) return;
            foreach (var st in list)
                foreach (var p in st.AndOr.Items)
                    foreach (var c in p.Commands)
                        CollectCommands(c, names, depth);
        }

        private void CollectCommands(Node node, List<string> names, int depth)
        {
            switch (node)
            {
                case Simple s:
                    foreach (var sub in s.Words.Concat(s.Assigns.Select(a => a.Value)).SelectMany(w => w.Substs))
                        TryCollect(sub.Body, names, depth);
                    if (s.Words.Count > 0 && Name(s.Words[0]) is { } n)
                    {
                        var args = s.Words.Skip(1).ToList();
                        if (IsChecked(n)) names.Add(n);
                        else if (n == "eval" && args.All(a => a.Literal)) TryCollect(string.Join(' ', args.Select(a => a.Value)), names, depth);
                        else if (Shells.Contains(n))
                            try { if (ShellBody(args, out _) is { } body) TryCollect(body, names, depth); } catch (Indeterminate) { }
                    }
                    break;
                case Group g: CollectCommands(g.Body, names, depth); break;
                case If f:
                    foreach (var (c, b) in f.Clauses) { CollectCommands(c, names, depth); CollectCommands(b, names, depth); }
                    if (f.Else is not null) CollectCommands(f.Else, names, depth);
                    break;
                case Loop l:
                    if (l.Condition is not null) CollectCommands(l.Condition, names, depth);
                    CollectCommands(l.Body, names, depth);
                    break;
                case Case k: foreach (var a in k.Arms) CollectCommands(a.Body, names, depth); break;
                case FuncDef d: CollectCommands(d.Body, names, depth); break;
                case Redirected r: CollectCommands(r.Inner, names, depth); break;
            }
        }

        private void TryCollect(string body, List<string> names, int depth)
        {
            try { CollectCommands(Parse(body), names, depth + 1); } catch (Indeterminate) { }
        }

        private static bool IsChecked(string name) =>
            !Succeeding.Contains(name) && !Tests.Contains(name) && name is not ("false" or "exit" or "return" or "set" or "shopt"
                or "eval" or "trap" or "exec" or "wait" or "break" or "continue" or "command" or "builtin"
                or "env" or "time");

        private static string? Name(Word w) => w.Expands ? null : Path.GetFileName(w.Value);

        // Paths that reach the same state go on the same way: keep one of them (its reasons stand for the rest).
        private static List<St> Guard(List<St> states)
        {
            if (states.Count > 1) states = states.Distinct(SameState.Instance).ToList();
            return states.Count > MaxStates ? throw new Indeterminate("it has too many paths to check") : states;
        }

        private static List<St> Bind(List<St> states, Func<St, List<St>> next)
        {
            var result = new List<St>();
            foreach (var s in states)
                if (s.Stopped) result.Add(s);
                else result.AddRange(next(s));
            return Guard(result);
        }

        private static St Lose(St before, St after, string reason) =>
            before.FaultLive && after.Status == 0 && after.FaultHit && after.Lost is null ? after with { Lost = reason } : after;

        // Lists and statements.

        private List<St> EvalList(List<Statement> list, St start, Ctx ctx)
        {
            var states = new List<St> { start };
            foreach (var stmt in list)
                states = Bind(states, s => EvalStatement(stmt, s, ctx).Select(r => Lose(s, r, SequenceLoss(s, ctx, stmt))).ToList());
            return states;
        }

        private string SequenceLoss(St s, Ctx ctx, Statement next)
        {
            var why = s.ErrExit && ctx.Suppressed ? $", because `set -e` is ignored in {ctx.SuppressedBy}"
                : s.ErrExit && s.Exempt ? ", because `set -e` ignores a failure on the left of `&&`"
                : ctx.NoInherit is not null ? $", because the command substitution `{ctx.NoInherit}` doesn't inherit `set -e`"
                : " (add `set -e`, or join them with `&&`)";
            return $"`{Short(next.Text)}` runs after `{FaultText}` fails and its status replaces the failure{why}";
        }

        private List<St> EvalStatement(Statement stmt, St s, Ctx ctx)
        {
            if (stmt.Background)
            {
                var jobs = EvalAndOr(stmt.AndOr, Isolate(s) with { Ran = false }, ctx with { Suppressed = false, SuppressedBy = null });
                return jobs.Select(j => Merge(s, j) with
                {
                    Status = 0, Exempt = false, FaultLive = false, Ran = s.Ran,
                    Jobs = s.Jobs.Add(new Job(j.Status, j.Ran, j.FaultLive, Short(stmt.AndOr.Items[0].Text), false)),
                    LastBang = s.Jobs.Count,
                }).ToList();
            }
            return EvalAndOr(stmt.AndOr, s, ctx)
                .Select(r => !r.Stopped && r.Status != 0 && r.ErrExit && !ctx.Suppressed && !r.Exempt ? r with { Exited = true } : r)
                .ToList();
        }

        private List<St> EvalAndOr(AndOr a, St s, Ctx ctx)
        {
            var n = a.Items.Count;
            var first = n > 1 ? ctx.Suppress($"an `&&` or `||` list (`{Short(a.Items[0].Text)} {a.Ops[0]} …`)") : ctx;
            var states = EvalPipeline(a.Items[0], s, n > 1 && a.Ops[0] == "&&" ? first with { Guard = true } : first);
            for (var i = 0; i < n - 1; i++)
            {
                var op = a.Ops[i];
                var next = a.Items[i + 1];
                var last = i + 1 == n - 1;
                states = Bind(states, prev =>
                {
                    var run = op == "&&" ? prev.Status == 0 : prev.Status != 0;
                    if (!run) return [prev.Status != 0 ? prev with { Exempt = true } : prev];
                    var c = last ? ctx : ctx.Suppress($"an `&&` or `||` list (`{Short(next.Text)}`)");
                    if (!last && a.Ops[i + 1] == "&&") c = c with { Guard = true };
                    if (op == "&&" || !prev.FaultLive) return EvalPipeline(next, prev, c);
                    // The right of `||` handles the failure: if it ends in 0, the `||` is what hid it.
                    var hid = $"`|| {Short(next.Text)}` runs when `{FaultText}` fails, and its status replaces the failure";
                    return EvalPipeline(next, prev with { FaultLive = false }, c)
                        .Select(r => r.Status != 0 ? r with { FaultLive = true } : r.Lost is null ? r with { Lost = hid } : r)
                        .ToList();
                });
            }
            return states;
        }

        private List<St> EvalPipeline(Pipeline p, St s, Ctx ctx)
        {
            if (p.Negated) ctx = ctx.Suppress($"`! {Short(p.Text)}`");
            List<St> results;
            if (p.Commands.Count == 1)
                results = EvalCommand(p.Commands[0], s, ctx).Select(r => r with { PipeStatus = [r.Status] }).ToList();
            else
            {
                // Each stage runs in a subshell; their outcomes combine in order.
                var partial = new List<(St State, ImmutableList<(int Status, bool Live)> Stages)> { (s, ImmutableList<(int Status, bool Live)>.Empty) };
                foreach (var stage in p.Commands)
                {
                    var nextPartial = new List<(St State, ImmutableList<(int Status, bool Live)> Stages)>();
                    foreach (var (state, stages) in partial)
                        foreach (var r in EvalCommand(stage, Isolate(state) with { Status = s.Status, FaultLive = false }, ctx))
                            nextPartial.Add((Merge(state, r), stages.Add((r.Status, r.FaultLive))));
                    partial = nextPartial;
                    if (partial.Count > MaxStates) throw new Indeterminate("it has too many paths to check");
                }
                results = partial.Select(x =>
                {
                    (int Status, bool Live) decided = x.State.PipeFail
                        ? x.Stages.LastOrDefault(t => t.Item1 != 0, (0, false))
                        : x.Stages[^1];
                    var (status, live) = decided;
                    var r = x.State with { Status = status, Exempt = false, FaultLive = live, PipeStatus = [.. x.Stages.Select(t => t.Status)] };
                    if (x.Stages.Any(t => t.Live) && !live && r.FaultHit && r.Lost is null)
                        r = r with { Lost = $"`{Short(p.Text)}`: a pipeline's status is its last command's, not `{FaultText}`'s (add `set -o pipefail`)" };
                    return r;
                }).ToList();
            }
            if (p.Negated)
            {
                // `!` can't tell the failure a test expects from a crash, a killed process or a command that never started.
                var inverted = $"`{Short(p.Text)}` exits 0 whenever `{FaultText}` fails, for any reason, even when it couldn't start " +
                    "(for a test that expects a failure, cite the command without `!` and give expected_exit_code and expected_output)";
                // `exit` and `return` leave before `!` applies: `! exit 0` exits 0.
                results = results.Select(r => r.Exited || r.Returned ? r : r with
                {
                    Status = r.Status == 0 ? 1 : 0, Exempt = true, FaultLive = false,
                    Lost = r.FaultLive && r.Lost is null ? inverted : r.Lost,
                }).ToList();
            }
            return results;
        }

        // A subshell's starting state: the parent's, without its result bookkeeping; the parent's jobs aren't its children.
        private static St Isolate(St s) => s with
        {
            Exited = false, Returned = false, LoopCtl = 0, Jobs = [.. s.Jobs.Select(j => j with { Foreign = true })],
        };

        // The parent after a subshell ran: its own shell state, the subshell's status and what the run saw.
        private static St Merge(St parent, St child) => parent with
        {
            Status = child.Status, Exempt = false, FaultLive = child.FaultLive, FaultHit = child.FaultHit,
            Lost = child.Lost, Ran = child.Ran, TargetTimes = child.TargetTimes, Skipped = child.Skipped ?? parent.Skipped,
            Jobs = parent.Jobs.AddRange(child.Jobs.Skip(parent.Jobs.Count).Where(j => j.Ran && !j.Collected).Select(j => j with { Foreign = true })),
        };

        // Commands.

        private List<St> EvalCommand(Node node, St s, Ctx ctx)
        {
            if (ctx.Depth > 12) throw new Indeterminate("it nests functions or shells too deeply to check");
            switch (node)
            {
                case Simple c: return EvalSimple(c, s, ctx);
                case Group { Subshell: false } g: return EvalList(g.Body, s, ctx);
                case Group g: return EvalList(g.Body, Isolate(s), ctx).Select(r => Merge(s, r)).ToList();
                case If f: return EvalIf(f, s, ctx);
                case Loop l: return EvalLoop(l, s, ctx);
                case Case k: return EvalCase(k, s, ctx);
                case FuncDef d: return [s.WithStatus(0) with { Funcs = s.Funcs.SetItem(d.Name, d.Body) }];
                case Redirected r:
                    var started = EvalSubsts(r.Substs, s, ctx);
                    return Bind(started, x => EvalCommand(r.Inner, x with { Status = s.Status }, ctx));
                default: throw new Indeterminate("it uses shell syntax fuseraft doesn't check");
            }
        }

        private List<St> EvalIf(If f, St s, Ctx ctx)
        {
            var results = new List<St>();
            var pending = new List<St> { s };
            foreach (var (condition, body) in f.Clauses)
            {
                var notTaken = new List<St>();
                var conditionCtx = ctx.Suppress($"the condition of `if {Short(Text(condition))}`") with { Guard = true };
                foreach (var start in pending)
                    foreach (var c in EvalList(condition, start, conditionCtx))
                    {
                        if (c.Stopped) { results.Add(c); continue; }
                        if (c.Status == 0) results.AddRange(EvalList(body, c, ctx));
                        else notTaken.Add(c.FaultLive
                            ? c with { FaultLive = false, Lost = c.Lost ?? $"`{FaultText}` is the condition of `if {Short(Text(condition))}`, so its failure picks a branch instead of failing the command" }
                            : c);
                    }
                pending = notTaken;
            }
            foreach (var p in pending)
                if (f.Else is not null) results.AddRange(EvalList(f.Else, p, ctx));
                else results.Add(p.WithStatus(0) with { Skipped = p.Skipped ?? $"`if {Short(Text(f.Clauses[0].Condition))}` can take no branch, and then it exits 0" });
            return Guard(results);
        }

        private List<St> EvalLoop(Loop l, St s, Ctx ctx)
        {
            var results = new List<St>();
            var loss = $"a `{l.Keyword}` loop's status is only its last pass's (add `set -e`)";
            if (l.Keyword is "for" or "select")
            {
                var counts = ForCounts(l);
                foreach (var count in counts)
                {
                    var states = new List<St> { s.WithStatus(0) };
                    var done = new List<St>();
                    for (var i = 0; i < count; i++)
                    {
                        states = Bind(states, prev => EvalList(l.Body, NextPass(prev, loss), ctx));
                        states = EndPass(states, done);
                    }
                    results.AddRange(done.Concat(states).Select(r => count == 0 ? r with { Skipped = r.Skipped ?? $"the `{l.Keyword}` loop can run zero times" } : r));
                }
                return Guard(results);
            }

            // while / until: the condition decides each pass; two passes stand for any number.
            var running = new List<St> { s with { Status = 0 } };
            var conditionCtx = ctx.Suppress($"the condition of `{l.Keyword} {Short(Text(l.Condition!))}`") with { Guard = true };
            for (var pass = 0; pass <= 2 && running.Count > 0; pass++)
            {
                var again = new List<St>();
                foreach (var start in running)
                {
                    var lastBody = start.Status;
                    foreach (var c in EvalList(l.Condition!, start, conditionCtx))
                    {
                        if (c.Stopped) { results.Add(c); continue; }
                        var enter = l.Keyword == "while" ? c.Status == 0 : c.Status != 0;
                        var after = c.FaultLive
                            ? c with { FaultLive = false, Lost = c.Lost ?? $"`{FaultText}` is the condition of `{l.Keyword} …`, so its failure ends or repeats the loop instead of failing the command" }
                            : c;
                        if (!enter || pass == 2)
                        {
                            results.Add(after.WithStatus(pass == 0 ? 0 : lastBody) with
                            {
                                Skipped = pass == 0 ? after.Skipped ?? $"the `{l.Keyword}` loop can run zero times" : after.Skipped,
                            });
                            continue;
                        }
                        var body = EvalList(l.Body, pass > 0 ? NextPass(after, loss) : after, ctx);
                        again.AddRange(EndPass(body, results));
                    }
                }
                running = Guard(again);
            }
            return Guard(results);
        }

        // How many passes a `for` can make, up to two: a literal word gives one item, and so does a glob (one that matches
        // nothing stays as it is); an unquoted expansion can give none or many. `select` and `for` without `in` can make any.
        private static int[] ForCounts(Loop l)
        {
            if (l.Keyword != "for" || l.Items is null) return [0, 1, 2];
            var least = 0;
            var many = false;
            foreach (var w in l.Items)
            {
                var quotedSingle = w.Raw.StartsWith('"') && w.Raw.EndsWith('"') && !w.Raw.Contains("$@") && !w.Raw.Contains("[@]");
                if (w.Literal || quotedSingle) least++;
                else if (!w.Expands) { least++; many = true; }
                else many = true;
            }
            least = Math.Min(least, 2);
            var most = many ? 2 : least;
            return [.. Enumerable.Range(least, most - least + 1)];
        }

        // Another pass begins: whatever the last one ended with is no longer the loop's status.
        private static St NextPass(St s, string loss) =>
            s.FaultLive ? s with { FaultLive = false, Lost = s.Lost ?? loss } : s;

        // Ends a pass: a break leaves the loop, a continue goes on, anything else that stops the list passes through.
        private static List<St> EndPass(List<St> states, List<St> done)
        {
            var next = new List<St>();
            foreach (var r in states)
            {
                if (r.LoopCtl == 1) done.Add(r with { LoopCtl = 0 });
                else if (r.LoopCtl == 2) next.Add(r with { LoopCtl = 0 });
                else if (r.Exited || r.Returned) done.Add(r);
                else next.Add(r);
            }
            return next;
        }

        private List<St> EvalCase(Case k, St s, Ctx ctx)
        {
            var starts = EvalSubsts(k.Subject.Substs, s, ctx);
            var results = new List<St>();
            foreach (var start in starts)
            {
                if (start.Stopped) { results.Add(start); continue; }
                var candidates = new List<int>();
                var exhaustive = false;
                for (var i = 0; i < k.Arms.Count; i++)
                {
                    var pats = k.Arms[i].Patterns;
                    if (k.Subject.Literal && pats.All(p => !p.Expands))
                    {
                        if (pats.Any(p => Glob(p.Value).IsMatch(k.Subject.Value))) { candidates.Add(i); exhaustive = true; break; }
                        continue;
                    }
                    candidates.Add(i);
                    if (pats.Any(p => p.Raw == "*")) { exhaustive = true; break; }
                }
                foreach (var arm in candidates)
                {
                    var states = new List<St> { start };
                    for (var i = arm; i < k.Arms.Count; i++)
                    {
                        states = Bind(states, x => EvalList(k.Arms[i].Body, x, ctx));
                        if (k.Arms[i].End == ";;&") throw new Indeterminate("its `case` uses `;;&`, which fuseraft doesn't check");
                        if (k.Arms[i].End != ";&") break;
                    }
                    results.AddRange(states);
                }
                if (!exhaustive)
                    results.Add(start.WithStatus(0) with { Skipped = start.Skipped ?? "no `case` pattern has to match, and then it exits 0" });
            }
            return Guard(results);
        }

        private static Regex Glob(string pattern) =>
            new("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.Singleline);

        // Command and process substitutions in words, run before the command. Returns states whose Status is the last
        // command substitution's (the status an assignment-only command takes).
        private List<St> EvalSubsts(IEnumerable<Subst> substs, St s, Ctx ctx)
        {
            var states = new List<St> { s };
            foreach (var sub in substs)
                states = Bind(states, x =>
                {
                    var body = Parse(sub.Body);
                    if (sub.Kind == SubstKind.Command)
                    {
                        var inherits = x.InheritErrExit && x.ErrExit;
                        var c = ctx with { NoInherit = x.ErrExit && !inherits ? $"$({Short(sub.Body)})" : ctx.NoInherit };
                        return EvalList(body, Isolate(x) with { ErrExit = inherits }, c with { Depth = ctx.Depth + 1 })
                            .Select(r => Merge(x, r)).ToList();
                    }
                    var arrow = sub.Kind == SubstKind.ProcessIn ? "<" : ">";
                    var why = $"`{arrow}({Short(sub.Body)})` is a process substitution, and nothing collects its status";
                    return EvalList(body, Isolate(x), ctx with { Counted = false, Uncounted = why, Depth = ctx.Depth + 1 })
                        .Select(r =>
                        {
                            var m = Merge(x, r) with { Status = x.Status, FaultLive = x.FaultLive };
                            return r.FaultLive && m.Lost is null
                                ? m with { Lost = $"`{arrow}({Short(sub.Body)})` is a process substitution, and nothing collects its status" }
                                : m;
                        }).ToList();
                });
            return states;
        }

        private List<St> EvalSimple(Simple c, St s, Ctx ctx)
        {
            var before = s.Status;
            var substs = c.Assigns.SelectMany(a => a.Value.Substs).Concat(c.Words.SelectMany(w => w.Substs)).Concat(c.RedirectSubsts).ToList();
            var hasCommandSubst = substs.Any(x => x.Kind == SubstKind.Command);
            var prepared = EvalSubsts(substs, s with { Status = 0 }, ctx);
            return Bind(prepared, x =>
            {
                var substStatus = hasCommandSubst ? x.Status : 0;
                var substLive = hasCommandSubst && x.FaultLive;
                x = x with { Status = before, FaultLive = s.FaultLive };
                foreach (var (name, value) in c.Assigns)
                {
                    if (value.Raw is "$?" or "\"$?\"") x = x with { Vars = x.Vars.SetItem(name, before) };
                    else if (value.Raw is "$!" or "\"$!\"") x = x with { Pids = x.Pids.SetItem(name, x.LastBang) };
                    else x = x with { Vars = x.Vars.Remove(name) };
                }
                if (c.Words.Count == 0)
                    return [x with { Status = substStatus, Exempt = false, FaultLive = substLive }];

                var results = Run(c, c.Words, x, ctx, before);
                if (!substLive) return results;
                var first = substs.First(x => x.Kind == SubstKind.Command);
                var ignored = $"`$({Short(first.Body)})` runs inside `{Short(c.Text)}`, which ignores its status";
                return results.Select(r => r.Status == 0 && r.FaultHit && r.Lost is null ? r with { Lost = ignored } : r).ToList();
            });
        }

        private List<St> Run(Simple c, List<Word> words, St s, Ctx ctx, int before)
        {
            var head = words[0];
            var name = Name(head);
            var args = words.Skip(1).ToList();
            if (name is null) return External(c, s, ctx);

            if (s.Funcs.TryGetValue(name, out var body))
            {
                var called = s with { Skipped = IsChecked(name) ? s.Skipped ?? $"the function `{name}` runs instead of the command `{name}`" : s.Skipped };
                return EvalCommand(body, called, ctx with { InFunction = true, Depth = ctx.Depth + 1 })
                    .Select(r => r.Returned ? r with { Returned = false, Exempt = false } : r with { Exempt = false })
                    .ToList();
            }

            switch (name)
            {
                case "false": return [s.WithStatus(1)];
                case "set": return [SetFlags(s, args).WithStatus(0)];
                case "shopt":
                    if (args.Count >= 2 && args.Skip(1).Any(a => a.Value == "inherit_errexit"))
                        s = s with { InheritErrExit = args[0].Value == "-s" };
                    return [s.WithStatus(0)];
                case "exit" or "return":
                {
                    var code = args.Count == 0 ? before : Code(args[0], s, before);
                    var r = s.WithStatus(code) with { FaultLive = code != 0 && (args.Count == 0 || args[0].Raw.Contains('$')) && s.FaultLive };
                    if (code == 0 && s.FaultLive) r = r with { Lost = r.Lost ?? $"`{Short(c.Text)}` exits 0 after `{FaultText}` fails" };
                    return [name == "exit" || !ctx.InFunction ? r with { Exited = true } : r with { Returned = true }];
                }
                case "break": return [s.WithStatus(0) with { LoopCtl = 1 }];
                case "continue": return [s.WithStatus(0) with { LoopCtl = 2 }];
                case "eval":
                    if (args.Any(a => !a.Literal)) throw new Indeterminate("`eval` runs a command built while it runs");
                    return EvalList(Parse(string.Join(' ', args.Select(a => a.Value))), s.WithStatus(0), ctx with { Depth = ctx.Depth + 1 })
                        .Select(r => r with { Exempt = false }).ToList();
                case "source" or ".":
                    if (args.Count == 0 || !args[0].Literal && !args[0].Raw.StartsWith('"')) throw new Indeterminate($"`{name}` runs a file named while it runs");
                    return External(c, s, ctx);
                case "trap":
                    if (args.Count == 0 || args[0].Value is "-p" or "-l") return [s.WithStatus(0)];
                    if (!args[0].Literal || !IsInert(args[0].Value)) throw new Indeterminate("a `trap` can change its exit status");
                    return [s.WithStatus(0)];
                case "coproc": throw new Indeterminate("`coproc` runs a command whose status nothing collects");
                case "exec":
                    if (args.Count == 0) return [s.WithStatus(0)];
                    return Run(c, args, s, ctx, before).Select(r => r with { Exited = true }).ToList();
                case "command" or "builtin":
                    if (args.Count == 0 || args[0].Value is "-v" or "-V") return [s.WithStatus(0), s.WithStatus(1)];
                    var without = s with { Funcs = s.Funcs.Remove(args[0].Value) };
                    return Run(c, args, without, ctx, before).Select(r => r with { Funcs = s.Funcs }).ToList();
                case "env":
                {
                    var rest = args.SkipWhile(a => a.Value.StartsWith('-') || a.Value.Contains('=')).ToList();
                    return rest.Count == 0 ? [s.WithStatus(0)] : Run(c, rest, s with { Funcs = ImmutableDictionary<string, Node>.Empty }, ctx, before)
                        .Select(r => r with { Funcs = s.Funcs }).ToList();
                }
                case "wait": return Wait(args, s);
            }

            if (Shells.Contains(name) && ShellBody(args, out var flags) is { } script)
            {
                var fresh = new St
                {
                    ErrExit = flags.Contains('e'), PipeFail = flags.Contains("pipefail"),
                    TargetTimes = s.TargetTimes, FaultHit = s.FaultHit, Ran = s.Ran, Lost = s.Lost, Skipped = s.Skipped,
                };
                return EvalList(Parse(script), fresh, Ctx.Top with { Counted = ctx.Counted, Depth = ctx.Depth + 1 })
                    .Select(r => Merge(s, r)).ToList();
            }
            // A test guarding other work can go either way; anywhere else, or when the command is only tests, it is a check.
            if (Tests.Contains(name)) {
                if (ctx.Guard && !_testsAreTheCheck) return [s.WithStatus(0), s.WithStatus(1)];
                var checkedTest = External(c, s, ctx, program: false);
                return checkedTest[0].FaultHit && !s.FaultHit ? checkedTest : [checkedTest[0], checkedTest[0].WithStatus(1)];
            }
            if (Succeeding.Contains(name)) return [s.WithStatus(0)];
            return External(c, s, ctx);
        }

        // A command whose own success or failure counts: the program the checks are about.
        private List<St> External(Simple c, St s, Ctx ctx, bool program = true)
        {
            s = s with
            {
                Ran = s.Ran || ctx.Counted && (program || _testsAreTheCheck),
                Skipped = ctx.Counted ? s.Skipped : s.Skipped ?? ctx.Uncounted,
            };
            if (_target is null)
            {
                _seen.TryAdd(c.Id, (Short(c.Text), c.Repeatable));
                return [s.WithStatus(0)];
            }
            if (_target.Value.Id != c.Id) return [s.WithStatus(0)];
            var time = s.TargetTimes + 1;
            return time == _target.Value.Time
                ? [s with { TargetTimes = time, Status = 1, Exempt = false, FaultHit = true, FaultLive = true }]
                : [s.WithStatus(0) with { TargetTimes = time }];
        }

        private static List<St> Wait(List<Word> args, St s)
        {
            if (args.Count == 0)
            {
                var r = s.WithStatus(0) with
                {
                    Jobs = [.. s.Jobs.Select(j => j.Collected || j.Foreign ? j : j with { Collected = true, FaultLive = false, Blind = true })],
                };
                return s.Jobs.Any(j => j.FaultLive && !j.Collected && !j.Foreign)
                    ? [r with { Lost = r.Lost ?? "`wait` with no job named exits 0 whatever the job returned (use `wait $!`)" }]
                    : [r];
            }
            if (args.Count != 1) throw new Indeterminate("it waits for several jobs, whose statuses fuseraft doesn't combine");
            var a = args[0].Raw.Trim('"');
            int index;
            if (a == "$!") index = s.LastBang;
            else if (a.StartsWith('%') && int.TryParse(a[1..], out var n)) index = n - 1;
            else if (VarName(a) is { } v && s.Pids.TryGetValue(v, out var p)) index = p;
            else throw new Indeterminate($"`wait {args[0].Raw}` names a job fuseraft can't follow");
            // With no job started, an unquoted `$!` expands to nothing: a bare `wait`.
            if (index < 0 && a == "$!" && args[0].Raw == "$!") return [s.WithStatus(0)];
            if (index < 0 || index >= s.Jobs.Count) return [s.WithStatus(127)];
            var job = s.Jobs[index];
            if (job.Foreign) return [s.WithStatus(127)];
            return [s with
            {
                Status = job.Status, Exempt = false, FaultLive = job.FaultLive, Ran = s.Ran || job.Ran,
                Jobs = s.Jobs.SetItem(index, job with { Collected = true }),
            }];
        }

        private static int Code(Word arg, St s, int before)
        {
            if (int.TryParse(arg.Value, out var literal) && !arg.Expands) return literal & 255;
            var raw = arg.Raw.Trim('"');
            if (raw == "$?") return before;
            var pipe = Regex.Match(raw, @"^\$\{PIPESTATUS\[(\d+)\]\}$");
            if (pipe.Success)
            {
                var i = int.Parse(pipe.Groups[1].Value);
                return i < s.PipeStatus.Count ? s.PipeStatus[i] : 0;
            }
            if (VarName(raw) is { } v && s.Vars.TryGetValue(v, out var value)) return value;
            throw new Indeterminate($"`exit {arg.Raw}` exits with a value fuseraft can't work out");
        }

        private static string? VarName(string raw)
        {
            var m = Regex.Match(raw, @"^\$(?:\{(\w+)\}|(\w+))$");
            return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
        }

        private static St SetFlags(St s, List<Word> args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i].Value;
                if (a.Length < 2 || a[0] is not ('-' or '+')) continue;
                var on = a[0] == '-';
                if (a.Contains('e')) s = s with { ErrExit = on };
                if (a.Contains('o') && i + 1 < args.Count)
                    s = args[++i].Value switch
                    {
                        "pipefail" => s with { PipeFail = on },
                        "errexit" => s with { ErrExit = on },
                        _ => s,
                    };
            }
            return s;
        }

        // The script a shell is given with -c, and its option letters ("pipefail" when -o pipefail is given).
        private static string? ShellBody(List<Word> args, out string flags)
        {
            flags = "";
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (a.Value == "-o" && i + 1 < args.Count) { flags += " " + args[++i].Value; continue; }
                if (a.Value.StartsWith('-') && a.Value.Length > 1)
                {
                    flags += a.Value[1..];
                    if (a.Value.Contains('c'))
                    {
                        if (i + 1 >= args.Count) return null;
                        if (!args[i + 1].Literal) throw new Indeterminate("`bash -c` runs a command built while it runs");
                        return args[i + 1].Value;
                    }
                    continue;
                }
                return null;
            }
            return null;
        }

        // A trap action that can't change the status it runs at: only plain simple commands fuseraft knows don't exit
        // (a function it calls, or a program it doesn't know, could be a function that does).
        private bool IsInert(string action) =>
            Parse(action).All(st => !st.Background && st.AndOr.Items.All(p => p.Commands.All(c =>
                c is Simple s && s.Words.Count > 0 && s.Words.SelectMany(w => w.Substs).Count() == 0 && Name(s.Words[0]) is { } n &&
                (Succeeding.Contains(n) || Tests.Contains(n) || n is "false" or "wait"))));
    }

    private static string Text(List<Statement> list) => string.Join("; ", list.Select(s => s.Text));

    private static string Short(string text)
    {
        var one = Regex.Replace(text, @"\s+", " ").Trim();
        return one.Length > 60 ? one[..57] + "…" : one;
    }

    // Parsing: just enough of the shell grammar to follow a status.

    private enum Kind { Word, Op, Redirect }
    private sealed record Token(Kind Kind, string Value, string Raw, Word? Word = null);

    private sealed class Parser(List<Token> tokens, Func<int> nextId, bool nested)
    {
        private int _i;
        private int _repeats = nested ? 1 : 0;
        public bool AtEnd => _i >= tokens.Count;
        public string Rest => string.Join(" ", tokens.Skip(_i).Take(4).Select(t => t.Raw));
        private Token? Peek => _i < tokens.Count ? tokens[_i] : null;
        private bool IsOp(string op) => Peek is { Kind: Kind.Op } t && t.Value == op;
        private bool IsWord(string w) => Peek is { Kind: Kind.Word } t && t.Raw == w;
        private bool AtArmEnd => IsOp(";;") || IsOp(";&") || IsOp(";;&");

        public List<Statement> ParseList(HashSet<string> stopWords, string? closer = null)
        {
            var list = new List<Statement>();
            while (true)
            {
                while (IsOp("\n") || IsOp(";")) _i++;
                if (AtEnd || (closer is not null && IsOp(closer)) || AtArmEnd ||
                    (Peek is { Kind: Kind.Word } w && stopWords.Contains(w.Raw)))
                    return list;
                var start = _i;
                var andOr = ParseAndOr();
                var background = false;
                if (IsOp("&")) { background = true; _i++; }
                list.Add(new Statement(Raw(start, _i), andOr, background));
                if (!(AtEnd || IsOp("\n") || IsOp(";") || background || (closer is not null && IsOp(closer)) || AtArmEnd ||
                      (Peek is { Kind: Kind.Word } s && stopWords.Contains(s.Raw))))
                    throw new FormatException(Rest);
            }
        }

        private AndOr ParseAndOr()
        {
            var items = new List<Pipeline> { ParsePipeline() };
            var ops = new List<string>();
            while (IsOp("&&") || IsOp("||"))
            {
                ops.Add(tokens[_i++].Value);
                while (IsOp("\n")) _i++;
                items.Add(ParsePipeline());
            }
            return new AndOr(items, ops);
        }

        private Pipeline ParsePipeline()
        {
            var start = _i;
            var negated = false;
            if (IsWord("time")) { _i++; if (IsWord("-p")) _i++; }
            while (IsWord("!")) { negated = !negated; _i++; }
            var commands = new List<Node> { ParseCommand() };
            while (IsOp("|") || IsOp("|&"))
            {
                _i++;
                while (IsOp("\n")) _i++;
                commands.Add(ParseCommand());
            }
            return new Pipeline(Raw(start, _i), negated, commands);
        }

        private Node ParseCommand()
        {
            var start = _i;
            Node c;
            if (IsOp("("))
            {
                _i++;
                var body = ParseList([], ")");
                Expect(")");
                c = new Group(Raw(start, _i), body, subshell: true);
            }
            else if (IsWord("{"))
            {
                _i++;
                var body = ParseList(["}"]);
                ExpectWord("}");
                c = new Group(Raw(start, _i), body, subshell: false);
            }
            else if (IsWord("if"))
            {
                _i++;
                var clauses = new List<(List<Statement>, List<Statement>)>();
                List<Statement>? otherwise = null;
                while (true)
                {
                    var cond = ParseList(["then"]);
                    ExpectWord("then");
                    var body = ParseList(["elif", "else", "fi"]);
                    clauses.Add((cond, body));
                    if (IsWord("elif")) { _i++; continue; }
                    if (IsWord("else")) { _i++; otherwise = ParseList(["fi"]); }
                    ExpectWord("fi");
                    break;
                }
                c = new If(Raw(start, _i), clauses, otherwise);
            }
            else if (IsWord("while") || IsWord("until"))
            {
                var keyword = tokens[_i++].Raw;
                _repeats++;
                var cond = ParseList(["do"]);
                ExpectWord("do");
                var body = ParseList(["done"]);
                ExpectWord("done");
                _repeats--;
                c = new Loop(Raw(start, _i), keyword, cond, null, body);
            }
            else if (IsWord("for") || IsWord("select"))
            {
                var keyword = tokens[_i++].Raw;
                if (Peek is not { Kind: Kind.Word }) throw new FormatException(Rest);
                _i++;
                List<Word>? items = null;
                while (IsOp("\n")) _i++;
                if (IsWord("in"))
                {
                    _i++;
                    items = [];
                    while (Peek is { Kind: Kind.Word, Word: { } w }) { items.Add(w); _i++; }
                }
                while (IsOp("\n") || IsOp(";")) _i++;
                ExpectWord("do");
                _repeats++;
                var body = ParseList(["done"]);
                _repeats--;
                ExpectWord("done");
                c = new Loop(Raw(start, _i), keyword, null, items, body);
            }
            else if (IsWord("case"))
            {
                _i++;
                if (Peek is not { Kind: Kind.Word, Word: { } subject }) throw new FormatException(Rest);
                _i++;
                while (IsOp("\n")) _i++;
                ExpectWord("in");
                var arms = new List<(List<Word>, List<Statement>, string)>();
                while (true)
                {
                    while (IsOp("\n") || IsOp(";")) _i++;
                    if (IsWord("esac")) { _i++; break; }
                    if (IsOp("(")) _i++;
                    var patterns = new List<Word>();
                    while (true)
                    {
                        if (Peek is not { Kind: Kind.Word, Word: { } p }) throw new FormatException(Rest);
                        patterns.Add(p);
                        _i++;
                        if (IsOp("|")) { _i++; continue; }
                        break;
                    }
                    Expect(")");
                    var body = ParseList(["esac"]);
                    var end = ";;";
                    if (AtArmEnd) end = tokens[_i++].Value;
                    arms.Add((patterns, body, end));
                }
                c = new Case(Raw(start, _i), subject, arms);
            }
            else if (IsWord("function"))
            {
                _i++;
                if (Peek is not { Kind: Kind.Word } name) throw new FormatException(Rest);
                _i++;
                if (IsOp("(")) { _i++; Expect(")"); }
                while (IsOp("\n")) _i++;
                _repeats++;
                var body = ParseCommand();
                _repeats--;
                return new FuncDef(Raw(start, _i), name.Raw, body);
            }
            else
            {
                var assigns = new List<(string, Word)>();
                var words = new List<Word>();
                var redirectSubsts = new List<Subst>();
                while (Peek is { Kind: Kind.Word or Kind.Redirect } t)
                {
                    _i++;
                    if (t.Kind == Kind.Redirect)
                    {
                        if (Peek is { Kind: Kind.Word, Word: { } target }) { redirectSubsts.AddRange(target.Substs); _i++; }
                        continue;
                    }
                    if (words.Count == 0 && Assignment(t.Raw) is { } name)
                    {
                        assigns.Add((name, t.Word! with { Raw = t.Raw[(name.Length + 1)..] }));
                        continue;
                    }
                    words.Add(t.Word!);
                }
                if (words.Count == 1 && assigns.Count == 0 && IsOp("(") && _i + 1 < tokens.Count && tokens[_i + 1] is { Kind: Kind.Op, Value: ")" })
                {
                    _i += 2;
                    while (IsOp("\n")) _i++;
                    _repeats++;
                    var body = ParseCommand();
                    _repeats--;
                    return new FuncDef(Raw(start, _i), words[0].Value, body);
                }
                if (_i == start) throw new FormatException(Rest);
                c = new Simple(Raw(start, _i), nextId(), _repeats > 0, assigns, words, redirectSubsts);
                return c;
            }

            var substs = new List<Subst>();
            while (Peek is { Kind: Kind.Redirect })
            {
                _i++;
                if (Peek is { Kind: Kind.Word, Word: { } target }) { substs.AddRange(target.Substs); _i++; }
            }
            return substs.Count > 0 ? new Redirected(Raw(start, _i), c, substs) : c;
        }

        private static string? Assignment(string raw)
        {
            var m = Regex.Match(raw, @"^([A-Za-z_]\w*)(\[[^\]]*\])?\+?=");
            return m.Success ? m.Groups[1].Value : null;
        }

        private void Expect(string op) { if (!IsOp(op)) throw new FormatException(Rest); _i++; }
        private void ExpectWord(string w) { if (!IsWord(w)) throw new FormatException(Rest); _i++; }

        private string Raw(int from, int to) =>
            string.Join(" ", tokens.Skip(from).Take(to - from).Where(t => t.Value != "\n").Select(t => t.Raw)).Trim();
    }

    private static class Lexer
    {
        public static List<Token> Lex(string s)
        {
            var tokens = new List<Token>();
            var heredocs = new Queue<(string Delimiter, bool StripTabs, bool Expands)>();
            var i = 0;
            while (i < s.Length)
            {
                var ch = s[i];
                if (ch is ' ' or '\t' or '\r') { i++; continue; }
                if (ch == '\\' && i + 1 < s.Length && s[i + 1] == '\n') { i += 2; continue; }
                if (ch == '#') { while (i < s.Length && s[i] != '\n') i++; continue; }
                if (ch == '\n')
                {
                    tokens.Add(new(Kind.Op, "\n", "\n"));
                    i++;
                    while (heredocs.Count > 0) i = SkipHeredoc(s, i, heredocs.Dequeue());
                    continue;
                }
                if (ch is '<' or '>' && i + 1 < s.Length && s[i + 1] == '(')
                {
                    var end = Balanced(s, i + 1, '(', ')');
                    var kind = ch == '<' ? SubstKind.ProcessIn : SubstKind.ProcessOut;
                    tokens.Add(new(Kind.Word, s[i..end], s[i..end], new Word(s[i..end], s[i..end], true, false, [new Subst(kind, s[(i + 2)..(end - 1)])])));
                    i = end;
                    continue;
                }
                if (ch == '(' && i + 1 < s.Length && s[i + 1] == '(' && ArithmeticEnd(s, i) is { } arithEnd)
                {
                    var raw = s[i..arithEnd];
                    if (!IsArithmetic(raw[2..^2])) throw new FormatException("((");
                    tokens.Add(new(Kind.Word, "((", raw, new Word(raw, "((", false, false, InnerSubsts(raw))));
                    i = arithEnd;
                    continue;
                }
                if (Operator(s, i) is { } op)
                {
                    tokens.Add(new(Kind.Op, op, op));
                    i += op.Length;
                    continue;
                }
                if (Redirect(s, i) is { } redirect)
                {
                    i += redirect.Length;
                    tokens.Add(new(Kind.Redirect, redirect, redirect));
                    if (redirect is "<<" or "<<-")
                    {
                        while (i < s.Length && s[i] is ' ' or '\t') i++;
                        var word = ReadWord(s, i);
                        if (word.Raw.Length == 0) throw new FormatException("<<");
                        tokens.Add(new(Kind.Word, word.Value, word.Raw, word));
                        heredocs.Enqueue((word.Value, redirect == "<<-", !word.Raw.Contains('\'') && !word.Raw.Contains('"') && !word.Raw.Contains('\\')));
                        i += word.Raw.Length;
                    }
                    continue;
                }
                var w = ReadWord(s, i);
                if (w.Raw.Length == 0) throw new FormatException(s[i..Math.Min(s.Length, i + 10)]);
                var after = i + w.Raw.Length;
                if (w.Raw.All(char.IsDigit) && Redirect(s, after) is { } fdRedirect)
                {
                    tokens.Add(new(Kind.Redirect, fdRedirect, w.Raw + fdRedirect));
                    i = after + fdRedirect.Length;
                    continue;
                }
                if (w.Raw == "[[")
                {
                    var close = TestEnd(s, after);
                    var raw = s[i..close];
                    tokens.Add(new(Kind.Word, "[[", raw, new Word(raw, "[[", false, false, InnerSubsts(raw))));
                    i = close;
                    continue;
                }
                tokens.Add(new(Kind.Word, w.Value, w.Raw, w));
                i = after;
            }
            if (heredocs.Count > 0) throw new FormatException("<<");
            return tokens;
        }

        private static string? Operator(string s, int i)
        {
            foreach (var op in new[] { ";;&", ";;", ";&", "&&", "||", "|&", "|", ";", "(", ")" })
                if (string.CompareOrdinal(s, i, op, 0, op.Length) == 0) return op;
            if (s[i] == '&' && !(i + 1 < s.Length && s[i + 1] == '>')) return "&";
            return null;
        }

        private static string? Redirect(string s, int i)
        {
            foreach (var r in new[] { "&>>", "&>", "<<<", "<<-", "<<", ">>", ">&", "<&", ">|", "<>", ">", "<" })
                if (string.CompareOrdinal(s, i, r, 0, r.Length) == 0)
                {
                    if (r is ">&" or "<&")
                    {
                        var j = i + 2;
                        while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '-')) j++;
                        return s[i..j];
                    }
                    return r;
                }
            return null;
        }

        // The end of `[[ … ]]` that starts before <paramref name="from"/>: operators inside are part of the test.
        private static int TestEnd(string s, int from)
        {
            var i = from;
            while (i < s.Length)
            {
                if (s[i] is ' ' or '\t') { i++; continue; }
                if (s[i] == '\n') throw new FormatException("[[");
                if (string.CompareOrdinal(s, i, "]]", 0, 2) == 0 && (i + 2 >= s.Length || s[i + 2] is ' ' or '\t' or '\n' or ';' or '&' or '|' or ')'))
                    return i + 2;
                if (s[i] is '(' or ')' or '<' or '>' or '&' or '|' or '!') { i++; continue; }
                var w = ReadWord(s, i);
                if (w.Raw.Length == 0) i++;
                else i += w.Raw.Length;
            }
            throw new FormatException("[[");
        }

        private static int? ArithmeticEnd(string s, int i)
        {
            try
            {
                var end = Balanced(s, i, '(', ')');
                return end >= 2 && s[end - 2] == ')' ? end : null;
            }
            catch (FormatException) { return null; }
        }

        // Text bash can evaluate as arithmetic; anything else in `$(( ))` or `(( ))` is an error whose effect varies.
        private static bool IsArithmetic(string body) =>
            Regex.IsMatch(Regex.Replace(body, @"\$\{[^}]*\}|\$\w+|\$[?!#$]", "0"), @"^[\w\s+\-*/%()<>=!&|^~?:,]*$");

        // The command substitutions inside text that isn't split into words (`[[ … ]]`, `(( … ))`).
        private static List<Subst> InnerSubsts(string raw)
        {
            var found = new List<Subst>();
            for (var j = 0; j < raw.Length; j++)
            {
                if (raw[j] == '\'') { var close = raw.IndexOf('\'', j + 1); if (close < 0) break; j = close; continue; }
                if (raw[j] == '$' && j + 1 < raw.Length && raw[j + 1] == '(' && !(j + 2 < raw.Length && raw[j + 2] == '('))
                {
                    var end = Balanced(raw, j + 1, '(', ')');
                    found.Add(new Subst(SubstKind.Command, raw[(j + 2)..(end - 1)]));
                    j = end - 1;
                }
                else if (raw[j] == '`')
                {
                    var end = Backtick(raw, j);
                    found.Add(new Subst(SubstKind.Command, raw[(j + 1)..(end - 1)].Replace("\\`", "`")));
                    j = end - 1;
                }
            }
            return found;
        }

        private static Word ReadWord(string s, int i)
        {
            var value = new StringBuilder();
            var substs = new List<Subst>();
            var expands = false;
            var globs = false;
            var start = i;
            while (i < s.Length)
            {
                var ch = s[i];
                if (ch is ' ' or '\t' or '\r' or '\n' or ';' or '|' or '(' or ')' or '<' or '>' or '&') break;
                if (ch == '\\') { if (i + 1 < s.Length) value.Append(s[i + 1]); i += 2; continue; }
                if (ch == '\'')
                {
                    var close = s.IndexOf('\'', i + 1);
                    if (close < 0) throw new FormatException("'");
                    value.Append(s, i + 1, close - i - 1);
                    i = close + 1;
                    continue;
                }
                if (ch == '"')
                {
                    var j = i + 1;
                    var inner = new StringBuilder();
                    while (j < s.Length && s[j] != '"')
                    {
                        if (s[j] == '\\' && j + 1 < s.Length)
                        {
                            if (s[j + 1] is '"' or '\\' or '$' or '`') inner.Append(s[j + 1]);
                            else inner.Append(s, j, 2);
                            j += 2;
                            continue;
                        }
                        if (s[j] == '$' || s[j] == '`')
                        {
                            var end = Expansion(s, j, substs);
                            expands = true;
                            inner.Append(s, j, end - j);
                            j = end;
                            continue;
                        }
                        inner.Append(s[j++]);
                    }
                    if (j >= s.Length) throw new FormatException("\"");
                    value.Append(inner);
                    i = j + 1;
                    continue;
                }
                if (ch == '$' || ch == '`')
                {
                    var end = Expansion(s, i, substs);
                    expands = true;
                    value.Append(s, i, end - i);
                    i = end;
                    continue;
                }
                if (ch is '*' or '?' or '[') globs = true;
                value.Append(ch);
                i++;
            }
            return new Word(s[start..i], value.ToString(), expands, globs, substs);
        }

        // An expansion starting at <paramref name="i"/> ($name, ${…}, $(…), $((…)), `…`); returns where it ends.
        private static int Expansion(string s, int i, List<Subst> substs)
        {
            if (s[i] == '`')
            {
                var end = Backtick(s, i);
                substs.Add(new Subst(SubstKind.Command, s[(i + 1)..(end - 1)].Replace("\\`", "`").Replace("\\$", "$").Replace("\\\\", "\\")));
                return end;
            }
            if (i + 1 >= s.Length) return i + 1;
            if (s[i + 1] == '(')
            {
                var end = Balanced(s, i + 1, '(', ')');
                if (i + 2 < s.Length && s[i + 2] == '(' && end >= 2 && s[end - 2] == ')')
                {
                    if (!IsArithmetic(s[(i + 3)..(end - 2)])) throw new FormatException("$((");
                    return end;
                }
                substs.Add(new Subst(SubstKind.Command, s[(i + 2)..(end - 1)]));
                return end;
            }
            if (s[i + 1] == '{')
            {
                var end = Balanced(s, i + 1, '{', '}');
                var body = s[(i + 2)..(end - 1)];
                if (body.Contains("$(") || body.Contains('`')) throw new FormatException("${");
                return end;
            }
            var k = i + 1;
            if (k < s.Length && (s[k] is '?' or '!' or '$' or '#' or '@' or '*' or '-' || char.IsDigit(s[k]))) return k + 1;
            while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] == '_')) k++;
            return k;
        }

        // Index just past the bracket matching the one at <paramref name="open"/>, skipping quoted text.
        private static int Balanced(string s, int open, char left, char right)
        {
            var depth = 0;
            for (var j = open; j < s.Length; j++)
            {
                var ch = s[j];
                if (ch == '\\') { j++; continue; }
                if (ch == '\'') { j = s.IndexOf('\'', j + 1); if (j < 0) break; continue; }
                if (ch == '"')
                {
                    j++;
                    while (j < s.Length && s[j] != '"') { if (s[j] == '\\') j++; j++; }
                    continue;
                }
                if (ch == left) depth++;
                else if (ch == right && --depth == 0) return j + 1;
            }
            throw new FormatException(left.ToString());
        }

        private static int Backtick(string s, int i)
        {
            for (var j = i + 1; j < s.Length; j++)
            {
                if (s[j] == '\\') { j++; continue; }
                if (s[j] == '`') return j + 1;
            }
            throw new FormatException("`");
        }

        private static int SkipHeredoc(string s, int i, (string Delimiter, bool StripTabs, bool Expands) doc)
        {
            while (i < s.Length)
            {
                var end = s.IndexOf('\n', i);
                var line = end < 0 ? s[i..] : s[i..end];
                i = end < 0 ? s.Length : end + 1;
                if ((doc.StripTabs ? line.TrimStart('\t') : line).TrimEnd('\r') == doc.Delimiter) return i;
                if (doc.Expands && (line.Contains("$(") || line.Contains('`'))) throw new FormatException("<<");
            }
            throw new FormatException("<<");
        }
    }
}
