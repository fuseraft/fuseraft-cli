using System.Diagnostics;
using fuseraft.Orchestration.Validation;

namespace FuseraftCli.Tests;

/// <summary>
/// Runs each command in bash with a stand-in <c>verify</c> that fails on the n-th call with a given first argument, and
/// checks the analyzer against what bash did: a command masks a failure when some run of <c>verify</c> fails and the command
/// still exits 0, or when it can exit 0 without running <c>verify</c> at all. Conditions are <c>[ -n "$C1" ]</c>, tried both
/// ways. Calls are told apart by argument, not order, so stages of a pipeline that race still fail the same call.
/// </summary>
public sealed class ShellExitStatusDifferentialTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft_shdiff_{Guid.NewGuid():N}");
    private readonly string _bin;
    private readonly string _work;

    public ShellExitStatusDifferentialTests()
    {
        _bin = Path.Combine(_dir, "bin");
        _work = Path.Combine(_dir, "work");
        Directory.CreateDirectory(_bin);
        Directory.CreateDirectory(_work);
        if (OperatingSystem.IsWindows()) return;
        var verify = Path.Combine(_bin, "verify");
        File.WriteAllText(verify, """
            #!/bin/sh
            label=$(printf '%s' "${1:--}" | tr -c 'A-Za-z0-9-' '_')
            lock="$VERIFY_STATE/.lock"
            while ! (set -C; : > "$lock") 2>/dev/null; do :; done
            n=0
            [ -f "$VERIFY_STATE/$label" ] && read -r n < "$VERIFY_STATE/$label"
            n=$((n + 1))
            echo "$n" > "$VERIFY_STATE/$label"
            rm -f "$lock"
            echo "verify ran"
            [ "$label:$n" = "${VERIFY_FAIL_AT:-}" ] && exit 1
            exit 0
            """.Replace("\r", ""));
        File.SetUnixFileMode(verify, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private (int Exit, Dictionary<string, int> Calls) Run(string command, string failAt, string c1)
    {
        var state = Path.Combine(_dir, "calls");
        if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        Directory.CreateDirectory(state);
        var psi = new ProcessStartInfo("/bin/bash") { WorkingDirectory = _work, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        psi.Environment.Clear();
        psi.Environment["PATH"] = $"{_bin}:/usr/bin:/bin";
        psi.Environment["HOME"] = _dir;
        psi.Environment["VERIFY_STATE"] = state;
        psi.Environment["VERIFY_FAIL_AT"] = failAt;
        psi.Environment["C1"] = c1;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(15_000)) { p.Kill(true); throw new TimeoutException(command); }
        // A background verify outlives the shell; it holds the pipes until it has counted and exited.
        if (!Task.WaitAll([stdout, stderr], 15_000)) throw new TimeoutException(command);
        var calls = Directory.GetFiles(state).Where(f => !Path.GetFileName(f).StartsWith('.')).ToDictionary(f => Path.GetFileName(f), f => int.Parse(File.ReadAllText(f).Trim()));
        return (p.ExitCode, calls);
    }

    /// <summary>What bash did: null when every failure of verify shows in the exit status, else how one didn't.</summary>
    private string? Bash(string command)
    {
        foreach (var c1 in new[] { "", "1" })
        {
            var baseline = Run(command, "", c1);
            if (baseline.Exit == 0 && baseline.Calls.Count == 0 && command.Contains("verify"))
                return $"exits 0 without running verify (C1='{c1}')";
            foreach (var (label, count) in baseline.Calls)
                for (var n = 1; n <= count; n++)
                    if (Run(command, $"{label}:{n}", c1).Exit == 0)
                        return $"exits 0 when call {n} of verify {label} fails (C1='{c1}')";
        }
        return null;
    }

    private static string Verdict(string command) =>
        ShellExitStatus.Classify(command).Kind switch
        {
            ShellVerdictKind.Safe => "safe",
            ShellVerdictKind.Unsafe => "unsafe",
            _ => "indeterminate",
        };

    public static TheoryData<string, string> Corpus => new()
    {
        // Plain commands and lists.
        { "verify", "safe" },
        { "verify a && verify b", "safe" },
        { "verify a; verify b", "unsafe" },
        { "set -e; verify a; verify b", "safe" },
        { "verify; echo done", "unsafe" },
        { "set -e; verify; echo done", "safe" },
        { "cd . && verify", "safe" },
        { "cd .; verify", "safe" },
        { "X=1 verify", "safe" },
        { "time verify", "safe" },
        { "verify || true", "unsafe" },
        { "verify || :", "unsafe" },
        { "verify || exit 1", "safe" },
        { "verify || exit", "safe" },
        { "verify || { echo failed; exit 1; }", "safe" },
        { "verify || verify again", "unsafe" },
        { "verify && echo ok || echo bad", "unsafe" },
        { "verify; rc=$?; echo \"rc=$rc\"; exit $rc", "safe" },
        { "verify; exit $?", "safe" },
        { "verify; exit 0", "unsafe" },
        { "! verify", "unsafe" },
        { "if ! verify; then exit 1; fi", "safe" },
        { "! verify && echo ok", "unsafe" },
        { "verify; ! exit $?", "safe" },
        { "f() { verify || ! return 0; }; f", "unsafe" },

        // Where set -e looks like protection but bash ignores it.
        { "set -e; verify a && verify b; echo done", "unsafe" },
        { "set -e; f() { verify; echo in; }; f || exit 1", "unsafe" },
        { "set -e; f() { verify; echo in; }; f", "safe" },
        { "f() { verify; echo in; }; f", "unsafe" },
        { "f() { verify; }; f", "safe" },
        { "set -e; f() { verify; }; f; f || true", "unsafe" },
        { "function f { verify; }; f", "safe" },
        { "f() { verify || return 0; }; f", "unsafe" },
        { "verify() { echo fake; }; verify", "unsafe" },
        { "set -e; ( verify; echo in ) || exit 1", "unsafe" },
        { "set -e; ( verify; echo in )", "safe" },
        { "set -e; { verify && true; }; echo done", "unsafe" },
        { "set -e; f() { verify && true; }; f; echo done", "safe" },
        { "set -e; eval 'verify && true'; echo done", "safe" },
        { "set -e; if verify; then echo ok; fi", "unsafe" },
        { "set -e\nf() {\n  verify\n  echo in\n}\nif f; then echo ok; else exit 1; fi", "unsafe" },
        { "set -e\nmain() {\n  verify a\n  verify b\n}\nmain \"$@\"", "safe" },

        // Command substitution.
        { "x=$(verify)", "safe" },
        { "set -e; x=$(verify); echo \"$x\"", "safe" },
        { "echo \"$(verify)\"", "unsafe" },
        { "set -e; echo \"$(verify)\"", "unsafe" },
        { "set -e; x=$(verify; echo hi)", "unsafe" },
        { "set -e; shopt -s inherit_errexit; x=$(verify; echo hi)", "safe" },
        { "set -e; g() { local x=$(verify); echo \"$x\"; }; g", "unsafe" },
        { "set -e; export X=$(verify)", "unsafe" },
        { "test \"$(verify)\" = \"verify ran\"", "unsafe" },
        { "x=`verify`", "safe" },
        { "[[ \"$(verify)\" == *ran* ]]", "unsafe" },
        { "echo $((1 + 2)); verify", "safe" },

        // Process substitution.
        { "cat <(verify)", "unsafe" },
        { "diff <(verify) <(echo 'verify ran')", "unsafe" },
        { "verify > >(cat)", "safe" },
        { "while read -r l; do echo \"$l\"; done < <(verify)", "unsafe" },

        // Pipelines.
        { "verify | tail -1", "unsafe" },
        { "set -o pipefail; verify | tail -1", "safe" },
        { "verify | cat", "unsafe" },
        { "echo y | verify", "safe" },
        { "printf 'a\\n' | verify", "safe" },
        { "verify | verify b", "unsafe" },
        { "set -o pipefail; verify | verify b", "safe" },
        { "verify 2>&1 | tee log", "unsafe" },
        { "set -eo pipefail; verify 2>&1 | tee log", "safe" },
        { "set -e; verify | while read -r l; do echo \"$l\"; done", "unsafe" },
        { "verify |& cat", "unsafe" },
        { "verify | grep -q ran", "unsafe" },
        { "verify | exit $?", "unsafe" },
        { "set -o pipefail; verify | exit $?", "safe" },

        // Background jobs and wait.
        { "verify &", "unsafe" },
        { "verify & wait", "unsafe" },
        { "verify & wait $!", "safe" },
        { "verify & pid=$!; wait $pid", "safe" },
        { "verify & sleep 0.1", "unsafe" },
        { "sleep 0 & verify", "safe" },
        { "verify a & verify b; wait $!", "unsafe" },
        { "verify a & verify b && wait $!", "safe" },
        { "verify & y=$(wait $!); echo \"$y\"", "unsafe" },
        { "verify & ( wait $! ) || exit 1; echo ok", "safe" },
        { "verify || wait $!", "unsafe" },
        { "verify a & verify b && wait", "unsafe" },
        { "if [ -n \"$C1\" ]; then verify & else true; fi; wait $!", "unsafe" },

        // case.
        { "case x in x) verify ;; esac", "safe" },
        { "case x in x) verify; echo done ;; esac", "unsafe" },
        { "case \"$C1\" in 1) verify ;; esac", "unsafe" },
        { "case \"$C1\" in 1) verify ;; *) exit 1 ;; esac", "safe" },
        { "case \"$C1\" in 1|2) verify ;; *) verify b ;; esac", "safe" },

        // eval, bash -c, source, traps.
        { "eval 'verify || true'", "unsafe" },
        { "eval verify", "safe" },
        { "set -e; eval 'for t in $C1; do verify; done'", "unsafe" },
        { "echo $(( [ -n x ] )); verify", "indeterminate" },
        { "cmd='verify || true'; eval \"$cmd\"", "indeterminate" },
        { "bash -c 'verify || true'", "unsafe" },
        { "bash -c \"verify; echo done\"", "unsafe" },
        { "sh -c 'verify'", "safe" },
        { "bash -ec 'verify; echo done'", "safe" },
        { "source /dev/null && verify", "safe" },
        { "src=/dev/null; . \"$src\" && verify", "safe" },
        { "f=x; source $f; verify", "indeterminate" },
        { "trap 'exit 0' EXIT; verify", "indeterminate" },
        { "cleanup() { exit 0; }; trap cleanup EXIT; verify", "indeterminate" },
        { "trap 'rm -f tmp.txt' EXIT; verify", "safe" },
        { "exec verify", "safe" },

        // if and loops.
        { "if verify; then echo ok; else exit 1; fi", "safe" },
        { "if verify; then echo ok; else echo bad; fi", "unsafe" },
        { "if [ -n \"$C1\" ]; then verify; fi", "unsafe" },
        { "if [ -n \"$C1\" ]; then verify; else true; fi", "unsafe" },
        { "! [ -n \"$C1\" ]; r=$?; verify || exit $r", "unsafe" },
        { "if [ -n \"$C1\" ]; then verify; else verify b; fi", "safe" },
        { "[ -n \"$C1\" ] && verify", "safe" },
        { "[ -n \"$C1\" ] || x=$(verify) && exit 1 || true", "unsafe" },
        { "for t in a b; do verify $t; done", "unsafe" },
        { "set -e; for t in a b; do verify $t; done", "safe" },
        { "set -e; for t in $C1; do verify; done", "unsafe" },
        { "for f in nomatch*.zz; do verify \"$f\" || exit 1; done", "safe" },
        { "for f in \"$C1\"; do verify || exit 1; done", "safe" },
        { "until verify; do sleep 0; done", "unsafe" },
        { "while verify; do break; done", "unsafe" },
        { "[[ -n x && -n y ]] && verify", "safe" },
        { "(( 1 + 1 )) && verify", "safe" },

        // Scripts.
        { "set -euo pipefail\nverify a\nverify b | tail -1\necho done", "safe" },
        { "verify a\nverify b", "unsafe" },
        { "#!/bin/bash\n# run the suite\nset -e\nverify\necho done", "safe" },
        { "set -e\ncat > conf <<EOF\nverify || true\nEOF\nverify", "safe" },
        { "set -e\ncat > conf <<-'EOF'\n\tverify | tail\n\tEOF\nverify", "safe" },
        { "set -e\nverify \\\n  --flag\necho done", "safe" },

        // No verification in it at all: nothing to mask.
        { "echo hi", "safe" },
        { "[ -n \"$C1\" ]", "safe" },
    };

    /// <summary>Commands put together at random (fixed seed) from the constructs above, nested up to three deep.</summary>
    public static TheoryData<string> Generated()
    {
        var data = new TheoryData<string>();
        var random = new Random(GeneratedSeed);
        var seen = new HashSet<string>();
        while (seen.Count < GeneratedCount)
        {
            var body = Compose(random, 3);
            var prefix = random.Next(4) switch { 0 => "set -e; ", 1 => "set -o pipefail; ", 2 => "set -eo pipefail; ", _ => "" };
            var command = prefix + body;
            if (command.Contains("verify") && seen.Add(command)) data.Add(command);
        }
        return data;
    }

    private const int GeneratedSeed = 20261231;
    private const int GeneratedCount = 300;

    private static string Compose(Random r, int depth)
    {
        string[] leaves = ["verify", "verify b", "echo x", "true", "false", "cd .", "exit 1", "exit $?", "[ -n \"$C1\" ]", "x=$(verify)", "wait $!"];
        if (depth == 0 || r.Next(5) == 0) return leaves[r.Next(leaves.Length)];
        string A() => Compose(r, depth - 1);
        return r.Next(18) switch
        {
            0 => $"{A()}; {A()}",
            1 => $"{A()} && {A()}",
            2 => $"{A()} || {A()}",
            3 => $"{A()} | {A()}",
            4 => $"{{ {A()}; }}",
            5 => $"( {A()} )",
            6 => $"if [ -n \"$C1\" ]; then {A()}; else {A()}; fi",
            7 => $"if {A()}; then {A()}; fi",
            8 => $"f{depth}() {{ {A()}; }}; f{depth}",
            9 => $"y=$( {A()} )",
            10 => $"echo \"$( {A()} )\"",
            11 => $"for t in $C1; do {A()}; done",
            12 => $"case \"$C1\" in 1) {A()} ;; *) {A()} ;; esac",
            13 => $"eval '{A().Replace("'", "")}'",
            14 => $"{A()} & {A()}",
            15 => $"cat <({A()})",
            16 => $"! {A()}",
            _ => $"{A()}\n{A()}",
        };
    }

    [Theory]
    [MemberData(nameof(Generated))]
    public void Generated_AnalyzerNeverAcceptsWhatBashMasks(string command)
    {
        if (OperatingSystem.IsWindows()) return;
        // Only one way round: the analyzer takes each condition as able to go either way, while here they all test the same
        // $C1, so it rejects some commands whose contradictory paths bash never takes.
        if (ShellExitStatus.Classify(command).Kind != ShellVerdictKind.Safe) return;
        var bash = Bash(command);
        Assert.True(bash is null, $"{command}\nbash: {bash}");
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void Analyzer_AgreesWithBash(string command, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var bash = Bash(command);
        var verdict = Verdict(command);
        // What bash did matches what the case says: a safe one never hides a failure, an unsafe one does.
        if (expected == "safe") Assert.True(bash is null, $"bash: {bash}");
        if (expected == "unsafe") Assert.True(bash is not null, "bash showed every failure");
        Assert.Equal(expected, verdict);
    }
}
