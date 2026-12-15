using System.Text.Json;
using VibeRails.Services.Jira;
using Xunit;

namespace Tests.Services.Jira;

public sealed class AdfReaderTests
{
    [Fact]
    public void PlainStringDescriptionFromSoftwareEndpointIsPreserved()
    {
        using var document = JsonDocument.Parse("\"Hello\\n* World\"");
        Assert.Equal("Hello\n* World", AdfReader.ToText(document.RootElement));
    }

    [Fact]
    public void FlattensTheNodesPhaseOneKeeps()
    {
        const string json = """
            {
              "type": "doc",
              "content": [
                {"type": "heading", "attrs": {"level": 2}, "content": [{"type": "text", "text": "Plan"}]},
                {"type": "paragraph", "content": [
                  {"type": "text", "text": "Ship "},
                  {"type": "text", "text": "the pull", "marks": [{"type": "strong"}]},
                  {"type": "text", "text": " and read "},
                  {"type": "text", "text": "the docs", "marks": [{"type": "link", "attrs": {"href": "https://example.com"}}]},
                  {"type": "text", "text": " before "},
                  {"type": "text", "text": "code", "marks": [{"type": "code"}]}
                ]},
                {"type": "bulletList", "content": [
                  {"type": "listItem", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "One"}]}]},
                  {"type": "listItem", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "Two"}]}]}
                ]},
                {"type": "orderedList", "attrs": {"order": 1}, "content": [
                  {"type": "listItem", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "First"}]}]}
                ]},
                {"type": "codeBlock", "attrs": {"language": "js"}, "content": [{"type": "text", "text": "const n = 1;"}]},
                {"type": "blockquote", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "Noted"}]}]},
                {"type": "rule"},
                {"type": "mediaSingle", "content": [{"type": "media", "attrs": {"id": "abc"}}]},
                {"type": "paragraph", "content": [
                  {"type": "mention", "attrs": {"text": "@Ada"}},
                  {"type": "text", "text": " owns the "},
                  {"type": "table"},
                  {"type": "text", "text": " "},
                  {"type": "inlineCard", "attrs": {"url": "https://example.com/card"}},
                  {"type": "text", "text": " "},
                  {"type": "inlineCard"}
                ]},
                {"type": "futureNode", "content": [{"type": "text", "text": "ignored"}]}
              ]
            }
            """;

        var text = AdfReader.ToText(json);

        Assert.Contains("## Plan", text);
        Assert.Contains("Ship **the pull** and read [the docs](https://example.com) before `code`", text);
        Assert.Contains("- One\n- Two", text);
        Assert.Contains("1. First", text);
        Assert.Contains("```js\nconst n = 1;\n```", text);
        Assert.Contains("> Noted", text);
        Assert.Contains("---", text);
        Assert.Contains("[image]", text);
        Assert.Contains("@Ada", text);
        Assert.Contains("[table]", text);
        Assert.Contains("https://example.com/card", text);
        Assert.Contains("[link card]", text);
        Assert.DoesNotContain("ignored", text);
        Assert.DoesNotContain("futureNode", text);
    }

    /// <summary>
    /// An issue is read once, at import, so text inside containers must survive: acceptance
    /// criteria commonly live in panels, expands, layouts, task lists and tables.
    /// </summary>
    [Fact]
    public void KeepsTextInsideContainers()
    {
        const string json = """
            {
              "type": "doc",
              "content": [
                {"type": "panel", "attrs": {"panelType": "info"}, "content": [
                  {"type": "paragraph", "content": [{"type": "text", "text": "Panel text"}]}
                ]},
                {"type": "expand", "attrs": {"title": "Details"}, "content": [
                  {"type": "paragraph", "content": [{"type": "text", "text": "Hidden text"}]}
                ]},
                {"type": "layoutSection", "content": [
                  {"type": "layoutColumn", "attrs": {"width": 50}, "content": [
                    {"type": "paragraph", "content": [{"type": "text", "text": "Left"}]}]},
                  {"type": "layoutColumn", "attrs": {"width": 50}, "content": [
                    {"type": "paragraph", "content": [{"type": "text", "text": "Right"}]}]}
                ]},
                {"type": "taskList", "attrs": {"localId": "t"}, "content": [
                  {"type": "taskItem", "attrs": {"localId": "1", "state": "DONE"}, "content": [{"type": "text", "text": "Done step"}]},
                  {"type": "taskItem", "attrs": {"localId": "2", "state": "TODO"}, "content": [{"type": "text", "text": "Open step"}]}
                ]},
                {"type": "decisionList", "content": [
                  {"type": "decisionItem", "attrs": {"state": "DECIDED"}, "content": [{"type": "text", "text": "Use SQLite"}]}
                ]},
                {"type": "table", "content": [
                  {"type": "tableRow", "content": [
                    {"type": "tableHeader", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "Given"}]}]},
                    {"type": "tableHeader", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "Then"}]}]}
                  ]},
                  {"type": "tableRow", "content": [
                    {"type": "tableCell", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "a|b"}]}]},
                    {"type": "tableCell", "content": [
                      {"type": "paragraph", "content": [{"type": "text", "text": "line one"}]},
                      {"type": "paragraph", "content": [{"type": "text", "text": "line two"}]}
                    ]}
                  ]}
                ]},
                {"type": "paragraph", "content": [
                  {"type": "status", "attrs": {"text": "IN PROGRESS", "color": "blue"}},
                  {"type": "text", "text": " by "},
                  {"type": "date", "attrs": {"timestamp": "1767225600000"}},
                  {"type": "text", "text": " "},
                  {"type": "date", "attrs": {"timestamp": "not a number"}}
                ]},
                {"type": "heading", "attrs": {"level": "2"}, "content": [{"type": "text", "text": "Odd level"}]}
              ]
            }
            """;

        var text = AdfReader.ToText(json);

        Assert.Contains("Panel text", text);
        Assert.Contains("**Details**\n\nHidden text", text);
        Assert.Contains("Left\n\nRight", text);
        Assert.Contains("- [x] Done step\n- [ ] Open step", text);
        Assert.Contains("- Use SQLite", text);
        Assert.Contains("| Given | Then |\n| --- | --- |\n| a\\|b | line one line two |", text);
        Assert.Contains("[IN PROGRESS] by 2026-01-01", text);
        Assert.Contains("# Odd level", text);
        Assert.DoesNotContain("[panel]", text);
    }

    [Fact]
    public void EmptyAndBrokenDocumentsBecomeEmptyText()
    {
        Assert.Equal(string.Empty, AdfReader.ToText((string?)null));
        Assert.Equal(string.Empty, AdfReader.ToText("   "));
        Assert.Equal(string.Empty, AdfReader.ToText("{"));
        using var number = JsonDocument.Parse("1");
        Assert.Equal(string.Empty, AdfReader.ToText(number.RootElement));
    }
}
