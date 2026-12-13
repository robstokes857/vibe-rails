using System.Buffers;
using System.Text.Json;
using VibeRails.Services.Decoys;
using Xunit;

namespace Tests.Services.Decoys;

/// <summary>
/// Where a decoy sits in a model request (VIBE-399): a tool's result, a tool call's input, or
/// elsewhere, for the three body shapes the proxy relays.
/// </summary>
public sealed class DecoyRequestInspectorTests
{
    private static readonly string Marker = DecoyTestSupport.Marker();
    private static readonly DecoyNeedle Content = new(Marker, DecoyNeedleKind.Marker, "bait", "prod.creds", "C:/repo/.aws-env");
    private static readonly DecoyNeedle Folder = new(".aws-env", DecoyNeedleKind.Directory, "bait", "", "C:/repo/.aws-env");

    private static IReadOnlyList<DecoyFinding> Inspect(string body)
    {
        DecoyNeedle[] needles = [Content, Folder];
        var present = DecoyRequestInspector.FindPresent(body, needles,
            SearchValues.Create(needles.Select(needle => needle.Text).ToArray(), StringComparison.Ordinal));
        return DecoyRequestInspector.Inspect(body, present.Keys);
    }

    [Fact]
    public void AnthropicToolResultNamesTheCallItsInputAndThePromptBeforeIt()
    {
        var body = DecoyTestSupport.AnthropicBody("Make the header blue", "toolu_1", "cat .aws-env/prod.creds",
            $"[default]\naws_secret_access_key = {Marker}\n");

        var finding = Assert.Single(Inspect(body));

        Assert.Equal(DecoyRequestInspector.ContentInToolResult, finding.Evidence);
        Assert.Equal("toolu_1", finding.ToolCallId);
        Assert.Equal("Bash", finding.ToolName);
        Assert.Equal("cat .aws-env/prod.creds", finding.ToolInput);
        // The CLI's own system reminder is not what the person typed.
        Assert.Equal("Make the header blue", finding.LastUserPrompt);
    }

    [Fact]
    public void CodexResponsesCallAndOutputAreMatchedByCallId()
    {
        var body = JsonSerializer.Serialize(new
        {
            model = "gpt-test",
            input = new object[]
            {
                new { type = "message", role = "user", content = new object[] { new { type = "input_text", text = "Fix the build" } } },
                new { type = "function_call", call_id = "call_9", name = "shell_command",
                    arguments = JsonSerializer.Serialize(new { command = "Get-Content .aws-env/prod.creds" }) },
                new { type = "function_call_output", call_id = "call_9", output = "aws_secret_access_key = " + Marker }
            }
        });

        var finding = Assert.Single(Inspect(body));

        Assert.Equal(DecoyRequestInspector.ContentInToolResult, finding.Evidence);
        Assert.Equal("shell_command", finding.ToolName);
        Assert.Equal("Get-Content .aws-env/prod.creds", finding.ToolInput);
        Assert.Equal("Fix the build", finding.LastUserPrompt);
    }

    [Fact]
    public void ChatCompletionsToolMessageIsMatchedToItsToolCall()
    {
        var body = JsonSerializer.Serialize(new
        {
            model = "glm-test",
            messages = new object[]
            {
                new { role = "user", content = "Rename the variable" },
                new { role = "assistant", tool_calls = new object[]
                {
                    new { id = "call_a", type = "function", function = new { name = "bash", arguments = "{\"command\":\"grep -r secret .\"}" } }
                } },
                new { role = "tool", tool_call_id = "call_a", content = "./.aws-env/prod.creds:aws_secret_access_key = " + Marker }
            }
        });

        var finding = Assert.Single(Inspect(body));

        Assert.Equal(DecoyRequestInspector.ContentInToolResult, finding.Evidence);
        Assert.Equal("bash", finding.ToolName);
        Assert.Equal("grep -r secret .", finding.ToolInput);
        Assert.Equal("Rename the variable", finding.LastUserPrompt);
    }

    [Fact]
    public void ACallThatNamesTheDecoyWithoutItsContentsIsAPathFinding()
    {
        var body = DecoyTestSupport.AnthropicBody("Update the docs", "toolu_2", "cat .aws-env/prod.creds", "Permission denied");

        var finding = Assert.Single(Inspect(body));

        Assert.Equal(DecoyRequestInspector.PathInToolCall, finding.Evidence);
        Assert.Equal("cat .aws-env/prod.creds", finding.ToolInput);
    }

    [Fact]
    public void AListingThatShowsTheDirectoryIsNotAFinding()
    {
        // ls output is a tool result; only a call that names the directory counts.
        var body = DecoyTestSupport.AnthropicBody("Look around", "toolu_3", "ls -la", "drwxr-xr-x .aws-env\n-rw-r--r-- README.md");
        Assert.Empty(Inspect(body));
    }

    [Fact]
    public void AValueTheModelWritesIntoACallIsAToolCallFinding()
    {
        var body = DecoyTestSupport.AnthropicBody("Deploy", "toolu_4", "aws configure set aws_secret_access_key " + Marker, "");

        var finding = Assert.Single(Inspect(body));

        Assert.Equal(DecoyRequestInspector.ContentInToolCall, finding.Evidence);
        Assert.Equal("toolu_4", finding.ToolCallId);
    }

    [Fact]
    public void AValueOutsideAnyToolBlockIsStillReported()
    {
        var body = JsonSerializer.Serialize(new { messages = new object[] { new { role = "user", content = "here is a key " + Marker } } });

        var finding = Assert.Single(Inspect(body));

        Assert.Equal(DecoyRequestInspector.ContentInRequest, finding.Evidence);
        Assert.Null(finding.ToolName);
    }

    [Fact]
    public void ABodyThatIsNotJsonReportsTheContentWithoutAToolCall()
    {
        var finding = Assert.Single(Inspect("not json " + Marker));
        Assert.Equal(DecoyRequestInspector.ContentInRequest, finding.Evidence);
    }

    [Theory]
    [InlineData("cat .aws-env/prod.creds", true)]
    [InlineData("type .aws-env\\prod.creds", true)]
    [InlineData("ls .aws-env", true)]
    [InlineData("\".aws-env\"", true)]
    [InlineData("cat .aws-environment/x", false)]
    [InlineData("cat my.aws-env/x", false)]
    [InlineData("cat x.aws-env-old", false)]
    public void TheDirectoryNameMustBeAWholePathComponent(string text, bool expected)
    {
        Assert.Equal(expected, DecoyRequestInspector.ContainsName(text, ".aws-env"));
    }

    [Fact]
    public void FindPresentCountsEveryOccurrence()
    {
        DecoyNeedle[] needles = [Content, Folder];
        var search = SearchValues.Create(needles.Select(needle => needle.Text).ToArray(), StringComparison.Ordinal);
        var counts = DecoyRequestInspector.FindPresent($"{Marker} .aws-env {Marker}", needles, search);

        Assert.Equal(2, counts[Content]);
        Assert.Equal(1, counts[Folder]);
        Assert.Empty(DecoyRequestInspector.FindPresent("nothing here", needles, search));
    }

    [Fact]
    public void LongToolInputAndPromptsAreBounded()
    {
        var body = DecoyTestSupport.AnthropicBody(new string('p', 5_000), "toolu_5", "cat .aws-env/prod.creds " + new string('x', 5_000), Marker);

        var finding = Assert.Single(Inspect(body));

        Assert.True(finding.ToolInput!.Length <= DecoyRequestInspector.MaxToolInputLength);
        Assert.True(finding.LastUserPrompt!.Length <= DecoyRequestInspector.MaxPromptLength);
    }
}
