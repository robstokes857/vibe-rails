using VibeRails.Utils;
using Xunit;

namespace Tests.Utils;

public class ArgumentParserTests
{
    [Fact]
    public void Parse_DesktopOwnerUsesTheBootstrapProtocolAndDoesNotConsumeCliArguments()
    {
        var desktop = ArgumentParser.Parse(["--vs-code-v1", "--owner-pid", "42"]);
        Assert.True(desktop.IsVsCodeMode);
        Assert.False(desktop.OpenBrowser);
        Assert.Equal(42, desktop.OwnerPid);
        Assert.Equal(42, ArgumentParser.Parse(["--vs-code-v1", "--owner-pid=42"]).OwnerPid);
        Assert.Null(ArgumentParser.Parse(["--vs-code-v1", "--parent-pid", "42"]).OwnerPid);
        var cli = ArgumentParser.Parse(["--env", "codex", "--", "--owner-pid", "42"]);
        Assert.Null(cli.OwnerPid);
        Assert.Equal(["--owner-pid", "42"], cli.ExtraArgs);
    }

    [Fact]
    public void Parse_MalformedOwnershipMustNotDisableTheWatch()
    {
        Assert.Equal(0, ArgumentParser.Parse(["--owner-pid"]).OwnerPid);
        Assert.Equal(0, ArgumentParser.Parse(["--owner-pid=oops"]).OwnerPid);
        Assert.Equal(0, ArgumentParser.Parse(["--owner-pid", "-1"]).OwnerPid);
        Assert.Equal(0, ArgumentParser.Parse(["--owner-pid=1", "--owner-pid", "2"]).OwnerPid);
    }

    [Fact]
    public void NativeLaunchIsAnExecutionChildAndStopsParsingAtTheSeparator()
    {
        var parsed = ArgumentParser.Parse(["--launch-run", "run-1", "--workdir", @"C:\repo"]);
        Assert.Equal("run-1", parsed.LaunchRunId);
        Assert.Equal(@"C:\repo", parsed.WorkDir);
        Assert.False(parsed.OpenBrowser);
        Assert.Equal("", ArgumentParser.Parse(["--launch-run"]).LaunchRunId);
        Assert.Null(ArgumentParser.Parse(["--env", "codex", "--", "--launch-run", "data"]).LaunchRunId);
    }

    [Fact]
    public void Parse_GitGuard_OpensFocusedBrowserMode()
    {
        var parsed = ArgumentParser.Parse(["--git-guard"]);

        Assert.True(parsed.IsGitGuardMode);
        Assert.True(parsed.OpenBrowser);
        Assert.True(parsed.ShutdownOnBrowserClose);
        Assert.False(parsed.IsLMBootstrap);
        Assert.False(parsed.IsVsCodeMode);
    }

    [Fact]
    public void Parse_DefaultWebMode_DoesNotSelectGitGuard()
    {
        var parsed = ArgumentParser.Parse([]);

        Assert.False(parsed.IsGitGuardMode);
        Assert.True(parsed.OpenBrowser);
    }

    [Fact]
    public void Parse_EnvId_IsReadAlongsideTheName()
    {
        // The name is still passed for display; the id is what the launch resolves.
        var parsed = ArgumentParser.Parse(["--env", "nightly", "--env-id", "42", "--workdir", @"C:\repo"]);

        Assert.Equal(42, parsed.EnvId);
        Assert.Equal("nightly", parsed.LMBootstrapCli);
        Assert.Equal(@"C:\repo", parsed.WorkDir);
    }

    [Theory]
    [InlineData("abc")]   // not a number
    [InlineData("0")]     // not a real row id
    [InlineData("-3")]
    public void Parse_UnusableEnvId_FallsBackToNameResolution(string value)
    {
        var parsed = ArgumentParser.Parse(["--env", "nightly", "--env-id", value]);

        Assert.Null(parsed.EnvId);
        Assert.Equal("nightly", parsed.LMBootstrapCli);
    }

    [Fact]
    public void Parse_EnvIdAfterTheSeparator_StaysWithTheCliPassthrough()
    {
        // Everything past `--` belongs to the LLM CLI. A `--env-id` there is the CLI's own flag,
        // and treating it as vb's would silently redirect the launch to another environment.
        var parsed = ArgumentParser.Parse(["--env", "nightly", "--", "--env-id", "42"]);

        Assert.Null(parsed.EnvId);
        Assert.Equal(["--env-id", "42"], parsed.ExtraArgs);
    }

    [Fact]
    public void Parse_TrailingEnvId_WithNoValue_IsIgnored()
    {
        var parsed = ArgumentParser.Parse(["--env", "nightly", "--env-id"]);

        Assert.Null(parsed.EnvId);
    }

    [Fact]
    public void Parse_StandaloneJobRun_DoesNotPretendItHasAnEnvironment()
    {
        var parsed = ArgumentParser.Parse(
            ["--workdir", @"C:\repo", "--job-run", "run-123", "--max-runtime", "45"]);

        Assert.Equal("run-123", parsed.JobRunId);
        Assert.Equal(@"C:\repo", parsed.WorkDir);
        Assert.Equal(45, parsed.MaxRuntimeMinutes);
        Assert.False(parsed.IsLMBootstrap);
        Assert.Null(parsed.LMBootstrapCli);
        Assert.Null(parsed.EnvId);
        Assert.False(parsed.OpenBrowser);
    }
}
