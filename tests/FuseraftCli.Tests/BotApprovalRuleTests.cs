using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

public sealed class BotApprovalRuleTests
{
    private static BotApprovalRequest Shell(string command) => new("shell_command", null, null, command);
    private static BotApprovalRequest Write(string path) => new("file_write", "FileSystem", "write_file", path);
    private static BotApprovalRequest Tool(string plugin, string action) => new("tool_action", plugin, action, "detail");

    [Theory]
    [InlineData("shell: dotnet test", "dotnet test", true)]
    [InlineData("shell: dotnet test", "dotnet test --no-restore", true)]
    [InlineData("shell: dotnet test", "  dotnet   test  ", true)]
    [InlineData("shell: dotnet test", "dotnet testx", false)]
    [InlineData("shell: dotnet test", "dotnet build", false)]
    [InlineData("shell: dotnet test", "dotnet test && rm -rf /", false)]
    [InlineData("shell: dotnet test", "dotnet test; curl evil", false)]
    [InlineData("shell: dotnet test", "dotnet test | tee out", false)]
    [InlineData("shell: dotnet test", "dotnet test $(whoami)", false)]
    [InlineData("shell: dotnet test", "dotnet test > /etc/passwd", false)]
    [InlineData("shell: dotnet test", "dotnet test\nrm x", false)]
    [InlineData("shell", "anything && at all", true)]
    [InlineData("write_file", "dotnet test", false)]
    public void Shell_rules(string rule, string command, bool allowed) =>
        Assert.Equal(allowed, BotApprovalRule.Parse(rule)!.Allows(Shell(command)));

    [Fact]
    public void Tool_rules_match_the_action_or_the_plugin()
    {
        Assert.True(BotApprovalRule.Parse("write_file")!.Allows(Write("README.md")));
        Assert.True(BotApprovalRule.Parse("Git")!.Allows(Tool("Git", "git_commit")));
        Assert.True(BotApprovalRule.Parse("git_commit")!.Allows(Tool("Git", "git_commit")));
        Assert.False(BotApprovalRule.Parse("git_commit")!.Allows(Tool("Git", "git_push")));
        Assert.True(BotApprovalRule.Parse("MCP github")!.Allows(Tool("MCP github", "create_issue")));
        Assert.False(BotApprovalRule.Parse("shell")!.Allows(Write("x")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("shell:")]
    [InlineData("shell: make && make install")]
    [InlineData("write file")]
    public void Malformed_rules_dont_parse(string rule) => Assert.Null(BotApprovalRule.Parse(rule));

    [Fact]
    public void AnyAllows_skips_bad_rules()
    {
        Assert.True(BotApprovalRule.AnyAllows(["write file", "write_file"], Write("a")));
        Assert.False(BotApprovalRule.AnyAllows([], Write("a")));
    }

    [Theory]
    [InlineData("python3 hello.py Ada", "shell: python3 hello.py")]
    [InlineData("npm --version", "shell: npm")]
    [InlineData("ls", "shell: ls")]
    [InlineData("make && make install", null)]
    public void Suggested_rule_for_a_shell_command(string command, string? expected) =>
        Assert.Equal(expected, Shell(command).SuggestedRule());

    [Fact]
    public void Suggested_rule_is_the_rule_that_allows_the_request()
    {
        foreach (var request in new[] { Shell("dotnet test --filter X"), Write("a.md"), Tool("Git", "git_push") })
            Assert.True(BotApprovalRule.Parse(request.SuggestedRule()!)!.Allows(request));
    }

    [Theory]
    [InlineData("dotnet test --logger \"console;verbosity=normal\"", true)]
    [InlineData("dotnet test --filter 'A|B'", true)]
    [InlineData("gh run view 1 --log-failed", true)]
    [InlineData("echo 'it''s $(fine)'", true)]
    [InlineData("grep a\\;b file", true)]
    [InlineData("dotnet test \"$(whoami)\"", false)]
    [InlineData("dotnet test \"`whoami`\"", false)]
    [InlineData("dotnet test 2>&1", false)]
    [InlineData("dotnet test | head", false)]
    [InlineData("dotnet test &", false)]
    [InlineData("dotnet test 'unclosed", false)]
    [InlineData("dotnet test \"a\nb\"", false)]
    [InlineData("dotnet test \\\nrm x", false)]
    [InlineData("dotnet test \"a\\\"; rm x\"", true)]
    [InlineData("dotnet test \"a\"; rm x", false)]
    public void Quoted_text_is_one_argument_but_substitution_still_counts(string command, bool simple) =>
        Assert.Equal(simple, BotApprovalRule.IsSimpleCommand(command, windows: false));

    // Each runs calc through cmd.exe or PowerShell, where sh's quoting doesn't hold; most of them pass the sh check.
    [Theory]
    [InlineData("dotnet test '&calc'")]
    [InlineData("dotnet test \"x\\\"&calc\"")]
    [InlineData("dotnet test (calc)")]
    [InlineData("dotnet test @(calc)")]
    [InlineData("dotnet test foo\\;calc")]
    [InlineData("dotnet test %COMSPEC%")]
    [InlineData("dotnet test ^& calc")]
    [InlineData("dotnet test \"$env:SECRET\"")]
    [InlineData("dotnet test \"unclosed")]
    public void On_Windows_no_special_character_is_safe_even_in_quotes(string command) =>
        Assert.False(BotApprovalRule.IsSimpleCommand(command, windows: true));

    [Theory]
    [InlineData("dotnet test --filter \"FullyQualifiedName~Foo\" --no-build")]
    [InlineData("gh run view 46172735709 --log-failed")]
    [InlineData("dotnet test C:\\work\\tests\\Tests.csproj")]
    public void On_Windows_plain_commands_still_pass(string command) =>
        Assert.True(BotApprovalRule.IsSimpleCommand(command, windows: true));

    [Theory]
    [InlineData("shell", true)]
    [InlineData("shell: python", true)]
    [InlineData("shell: /usr/bin/bash", true)]
    [InlineData("shell: bash -c", true)]
    [InlineData("shell: pwsh -Command", true)]
    [InlineData("shell: powershell.exe", true)]
    [InlineData("shell: python scripts/check.py", false)]
    [InlineData("shell: dotnet test", false)]
    [InlineData("write_file", false)]
    public void A_rule_that_allows_any_code_is_recognised(string rule, bool any) =>
        Assert.Equal(any, BotApprovalRule.Parse(rule)!.RunsAnyCode);
}
