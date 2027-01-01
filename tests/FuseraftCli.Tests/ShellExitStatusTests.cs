using fuseraft.Orchestration.Validation;

namespace FuseraftCli.Tests;

public class ShellExitStatusTests
{
    // Ordinary commands whose exit status is the work's own: none of these can exit 0 after a program in them failed.
    [Theory]
    [InlineData("pytest")]
    [InlineData("pytest tests/ -v 2>&1")]
    [InlineData("cd app && npm test")]
    [InlineData("cd app; npm test")]
    [InlineData("export CI=1; dotnet test --no-restore > test.log 2>&1")]
    [InlineData("CI=1 FOO=bar npm test")]
    [InlineData("if ! grep -q version setup.cfg; then echo 'no version' >&2; exit 1; fi; pytest")]
    [InlineData("if ! pytest; then exit 1; fi")]
    [InlineData("mkdir -p build && make test")]
    [InlineData("pytest || exit 1")]
    [InlineData("pytest || exit")]
    [InlineData("pytest || { echo 'tests failed'; exit 1; }")]
    [InlineData("make test || (echo failed; exit 1)")]
    [InlineData("set -o pipefail; pytest | tail -n 20")]
    [InlineData("set -euo pipefail; pytest 2>&1 | tee test.log")]
    [InlineData("pytest 2>&1 | tee test.log; exit ${PIPESTATUS[0]}")]
    [InlineData("pytest; rc=$?; echo \"exit $rc\"; exit $rc")]
    [InlineData("echo y | ./install.sh")]
    [InlineData("printf 'a\\nb\\n' | python count.py")]
    [InlineData("echo \"pytest || true\"")]
    [InlineData("grep -q 'ok' out.txt")]
    [InlineData("python -c 'import sys; sys.exit(0 if 1 else 1)'")]
    [InlineData("node server.js & pid=$!; sleep 1; curl -f localhost:3000/health && kill $pid && wait $pid")]
    [InlineData("pytest & wait $!")]
    [InlineData("if [ -f x ]; then pytest; else exit 1; fi")]
    [InlineData("if pytest; then echo passed; else exit 1; fi")]
    [InlineData("set -e\nfor t in a b; do ./run $t; done")]
    [InlineData("for f in tests/*.py; do python \"$f\" || exit 1; done")]
    [InlineData("set -e\npytest\necho done")]
    [InlineData("set -e\ncat <<EOF > conf\nx || true\nEOF\npytest")]
    [InlineData("cat <<-'END' > conf\n\tpytest | tail\n\tEND\npytest")]
    [InlineData("pytest # || true")]
    [InlineData("x=$(pytest)")]
    [InlineData("set -e; out=$(pytest); echo \"$out\"")]
    [InlineData("set -e; shopt -s inherit_errexit; out=$(pytest; echo done)")]
    [InlineData("bash -c 'pytest'")]
    [InlineData("bash -ec 'pytest; echo done'")]
    [InlineData("eval 'pytest'")]
    [InlineData("( cd app && npm test )")]
    [InlineData("case $OS in linux) make ;; *) exit 1 ;; esac")]
    [InlineData("run() { pytest; }; run")]
    [InlineData("set -e; f() { pytest; echo in; }; f")]
    [InlineData("set -e\nmain() {\n  pytest a\n  pytest b\n}\nmain \"$@\"")]
    [InlineData("source .venv/bin/activate && pytest")]
    [InlineData("trap 'rm -f tmp.txt' EXIT; pytest")]
    [InlineData("[[ -n $CI && -f setup.cfg ]] && pytest")]
    [InlineData("(( RETRIES > 0 )) && pytest")]
    [InlineData("echo $((1 + 2)); pytest")]
    public void Safe(string command) => Assert.Equal(ShellVerdict.Safe, ShellExitStatus.Classify(command));

    [Theory]
    [InlineData("pytest || true", "`|| true`")]
    [InlineData("! python weather.py Atlantis", "exits 0 whenever `python weather.py Atlantis` fails, for any reason, even when it couldn't start")]
    [InlineData("! grep -q ERROR app.log", "exits 0 whenever `grep -q ERROR app.log` fails")]
    [InlineData("! pytest && echo ok", "exits 0 whenever `pytest` fails")]
    [InlineData("test -f dist/app.js || true", "`|| true` runs when `test -f dist/app.js` fails")]
    [InlineData("grep -q PASSED report.txt | cat", "a pipeline's status")]
    [InlineData("[ -d build ] || mkdir build && make test", "`|| mkdir build` runs when `[ -d build ]` fails")]
    [InlineData("if grep -q PASSED report.txt; then echo ok; fi", "picks a branch")]
    [InlineData("pytest || :", "`|| :`")]
    [InlineData("pytest || echo failed", "`|| echo failed`")]
    [InlineData("pytest || exit 0", "`|| exit 0`")]
    [InlineData("pytest || pytest --last-failed", "`|| pytest --last-failed`")]
    [InlineData("pytest && echo ok || echo bad", "`|| echo bad`")]
    [InlineData("pytest || { echo failed; true; }", "`|| { echo failed ; true ; }`")]
    [InlineData("pytest || { echo failed; false; }; echo done", "`echo done` runs after `pytest` fails")]
    [InlineData("pytest | tail -n 20", "a pipeline's status is its last command's")]
    [InlineData("pytest 2>&1 | grep passed", "add `set -o pipefail`")]
    [InlineData("dotnet test |& tee log", "a pipeline's status")]
    [InlineData("pytest; echo done", "`echo done` runs after `pytest` fails")]
    [InlineData("pytest\nexit 0", "`exit 0` exits 0 after `pytest` fails")]
    [InlineData("pytest; true", "`true` runs after")]
    [InlineData("pytest a; pytest b", "`pytest b` runs after `pytest a` fails")]
    [InlineData("pytest &", "`pytest &` runs in the background")]
    [InlineData("node server.js & sleep 1; curl -f localhost:3000/health", "`node server.js &` runs in the background")]
    [InlineData("pytest & wait", "`wait` with no job named")]
    [InlineData("if pytest; then echo ok; fi", "the condition of `if pytest`")]
    [InlineData("if pytest; then echo ok; else echo failed; fi", "picks a branch")]
    [InlineData("if [ -f x ]; then pytest; fi", "can take no branch")]
    [InlineData("for t in a b; do ./run $t; done", "a `for` loop's status is only its last pass's")]
    [InlineData("set -e; for t in $TESTS; do pytest $t; done", "can run zero times")]
    [InlineData("while read t; do ./run $t; done < list", "can run zero times")]
    [InlineData("until pytest; do sleep 1; done", "the condition of `until")]
    [InlineData("( pytest || true )", "`|| true`")]
    [InlineData("{ pytest; echo done; }", "`echo done` runs after")]
    [InlineData("bash -c 'pytest || true'", "`|| true`")]
    [InlineData("set -e\npytest || true\necho done", "`|| true`")]
    [InlineData("set -e\nset +e\npytest\necho done", "`echo done` runs after")]
    [InlineData("set -o pipefail\nset +o pipefail\npytest | tail", "a pipeline's status")]
    [InlineData("pytest() { echo fake; }; pytest", "the function `pytest` runs instead of the command")]
    [InlineData("echo \"$(pytest)\"", "`$(pytest)` runs inside `echo \"$(pytest)\"`, which ignores its status")]
    [InlineData("set -e; export OUT=$(pytest)", "`$(pytest)` runs inside")]
    [InlineData("set -e; f() { local out=$(pytest); echo \"$out\"; }; f", "`$(pytest)` runs inside `local")]
    [InlineData("result=$(pytest || true)\ntest -n \"$result\"", "`|| true`")]
    [InlineData("set -e; x=$(pytest; echo hi)", "doesn't inherit `set -e`")]
    [InlineData("set -e; pytest a && pytest b; echo done", "`set -e` ignores a failure on the left of `&&`")]
    [InlineData("set -e; { pytest && true; }; echo done", "on the left of `&&`")]
    [InlineData("set -e; f() { pytest; echo in; }; f || exit 1", "`set -e` is ignored in an `&&` or `||` list")]
    [InlineData("set -e; ( pytest; echo in ) || exit 1", "`set -e` is ignored")]
    [InlineData("set -e\nf() {\n  pytest\n  echo in\n}\nif f; then echo ok; else exit 1; fi", "ignored in the condition of `if f`")]
    [InlineData("f() { pytest || return 0; }; f", "`|| return 0` runs when `pytest` fails")]
    [InlineData("cat <(pytest)", "process substitution")]
    [InlineData("diff <(pytest) expected.txt", "`<(pytest)` is a process substitution")]
    [InlineData("case $OS in linux) pytest ;; esac", "no `case` pattern has to match")]
    [InlineData("case x in x) pytest; echo done ;; esac", "`echo done` runs after")]
    [InlineData("eval 'pytest || true'", "`|| true`")]
    [InlineData("pytest & y=$(wait $!); echo \"$y\"", "in the background")]
    public void Unsafe(string command, string reason)
    {
        var verdict = ShellExitStatus.Classify(command);
        Assert.Equal(ShellVerdictKind.Unsafe, verdict.Kind);
        Assert.Contains(reason, verdict.Reason);
    }

    // Commands whose effect on the status can't be read from their text.
    [Theory]
    [InlineData("echo 'unterminated", "can't read")]
    [InlineData("if pytest; then", "can't read")]
    [InlineData("cat <<EOF\nnever closed", "can't read")]
    [InlineData("cat <<EOF\n$(pytest)\nEOF", "can't read")]
    [InlineData("echo $(( [ -n x ] ))", "can't read")]
    [InlineData("cmd='pytest || true'; eval \"$cmd\"", "`eval` runs a command built while it runs")]
    [InlineData("bash -c \"$CMD\"", "`bash -c` runs a command built")]
    [InlineData("source $ENV_FILE; pytest", "`source` runs a file named while it runs")]
    [InlineData("trap 'exit 0' EXIT; pytest", "a `trap` can change its exit status")]
    [InlineData("cleanup() { rm -f x; exit 0; }; trap cleanup EXIT; pytest", "a `trap`")]
    [InlineData("pytest; exit $code", "`exit $code` exits with a value")]
    [InlineData("pytest a & p1=$!; pytest b & p2=$!; wait $p1 $p2", "several jobs")]
    [InlineData("pytest & wait $pid", "`wait $pid` names a job")]
    [InlineData("case x in x) pytest ;;& esac", "`;;&`")]
    [InlineData("coproc pytest", "`coproc`")]
    public void Indeterminate(string command, string reason)
    {
        var verdict = ShellExitStatus.Classify(command);
        Assert.Equal(ShellVerdictKind.Indeterminate, verdict.Kind);
        Assert.Contains(reason, verdict.Reason);
    }

    [Fact]
    public void ATooBranchyCommand_IsIndeterminate()
    {
        // Each saved status tells the paths apart, so none merge: 2^14 of them.
        var command = string.Join("\n", Enumerable.Range(0, 14).Select(i => $"[ -f f{i} ]; r{i}=$?")) + "\npytest";
        Assert.Equal(ShellVerdictKind.Indeterminate, ShellExitStatus.Classify(command).Kind);
        Assert.Contains("too many paths", ShellExitStatus.Classify(command).Reason);
    }

    [Fact]
    public void PathsThatMeetAgain_AreCheckedOnce()
    {
        var command = "set -euo pipefail\n" +
            string.Join("\n", Enumerable.Range(0, 200).Select(i => $"if [ -f f{i} ]; then ./step{i} | tee log{i}; else exit 1; fi"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(ShellVerdictKind.Safe, ShellExitStatus.Classify(command).Kind);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
    }

    [Fact]
    public void Masking_IsTheReasonOfAnyVerdictButSafe()
    {
        Assert.Null(ShellExitStatus.Masking("pytest"));
        Assert.Contains("`|| true`", ShellExitStatus.Masking("pytest || true"));
        Assert.Contains("`eval`", ShellExitStatus.Masking("eval \"$x\""));
    }
}
