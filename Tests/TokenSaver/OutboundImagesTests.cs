using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using TokenSaver;
using Xunit;

namespace Tests.TokenSaver;

public class OutboundImagesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Synthetic low-contrast gradient with two broad high-contrast targets. No workstation content.
    internal static byte[] Fixture(bool png, bool fine = false, int w = 800, int h = 600)
    {
        var pixels = new byte[w * h * 3];
        var random = new Random(421);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            bool bright = x is > 100 and < 280 && y is > 100 and < 160;
            var level = bright ? 240 : 35 + x * 90 / w + random.Next(8);
            if (fine && y is > 250 and < 270 && x % 4 == 0) level = 245;
            pixels.AsSpan((y * w + x) * 3, 3).Fill((byte)level);
        }
        return png ? ScreenshotCodec.WritePng(pixels, w, h, false) : ScreenshotCodec.WriteJpeg(pixels, w, h, false);
    }

    internal static string Request(string url, string cue = "Screenshot overview", string extra = "") =>
        $$$"""{"input":[{"role":"user","content":[{"type":"input_text","text":"{{{cue}}}"},{"image_url":"{{{url}}}","type":"input_image"}]}{{{extra}}}],"temperature":1.00}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SmallDeterministicResizePreservesContrastAndCannotCompound(bool png)
    {
        string mime = png ? "png" : "jpeg";
        var url = "data:image/" + mime + ";base64," + Convert.ToBase64String(Fixture(png));
        var original = Encoding.UTF8.GetBytes(Request(url));
        var copy = original.ToArray();
        var report = new ImageReport();
        var result = OutboundImages.Rewrite(original, report, Ct);
        Assert.Equal(1, report.Resized);
        Assert.Equal(original.Length - result.Length, report.BytesSaved);
        Assert.True(report.BytesSaved > 0);
        Assert.Equal(copy, original);
        Assert.EndsWith("\"temperature\":1.00}", Encoding.UTF8.GetString(result));
        using var json = JsonDocument.Parse(result);
        var value = json.RootElement.GetProperty("input")[0].GetProperty("content")[1].GetProperty("image_url").GetString()!;
        var bytes = Convert.FromBase64String(value.Split(',')[1]);
        if (png)
        {
            Assert.Equal(760, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)));
            Assert.Equal(570, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
        }
        var pixels = png ? ScreenshotCodec.ReadPng(bytes, 760, 570, verifyOutput: true) : ScreenshotCodec.ReadJpeg(bytes, 760, 570);
        Assert.True(pixels[(120 * 760 + 130) * 3] > 210);
        Assert.True(pixels[(120 * 760 + 60) * 3] < 90);
        var warm = new ImageReport();
        Assert.Equal(result, OutboundImages.Rewrite(original, warm, Ct));
        Assert.Equal(1, warm.CacheHits);
        Assert.Same(result, OutboundImages.Rewrite(result, new(), Ct));
    }

    [Fact]
    public void DenseStrokesTinyInvalidAndCoordinateSensitiveInputsKeepAllPixels()
    {
        var file = Fixture(true);
        var url = "data:image/png;base64," + Convert.ToBase64String(file);
        foreach (var cue in new[] { "Screenshot click target (4,4)", "Screenshot (760, 443)", "Screenshot exact layout", "Screenshot code logs", "unknown" })
            Unchanged(Request(url, cue));
        Unchanged(Request(url, extra: """,{"type":"computer_call_output","output":{"type":"computer_screenshot"}}"""));
        Unchanged(Request(url).Replace("\"temperature\"", "\"input\":[],\"temperature\""));
        Unchanged(Request("data:image/png;base64,!!!"));
        Unchanged(Request("https://example.invalid/image.png"));
        Unchanged(Request("data:image/jpeg;base64," + Convert.ToBase64String(file)));
        file[^5] ^= 1;
        foreach (var image in new[] { file, Fixture(true, true), Fixture(true, false, 64, 64) })
            Unchanged(Request("data:image/png;base64," + Convert.ToBase64String(image)));

        static void Unchanged(string payload)
        {
            var body = Encoding.UTF8.GetBytes(payload);
            Assert.Same(body, OutboundImages.Rewrite(body, new(), Ct));
        }
    }

    /// <summary>
    /// Review of VIBE-421: the decision was made again on every request over the whole
    /// conversation, so a later "fix the login page" ("log") sent a resized screenshot at full
    /// size again, and a later cue resized one sent at full size before. Either changes the
    /// conversation prefix the provider has cached. Each image now keeps its first decision.
    /// </summary>
    [Fact]
    public void AnImageKeepsItsDecisionWhateverLaterMessagesSay()
    {
        var first = "data:image/png;base64," + Convert.ToBase64String(Fixture(true));
        var second = "data:image/jpeg;base64," + Convert.ToBase64String(Fixture(false));
        string User(string text, string? url = null) => url is null
            ? $$$"""{"role":"user","content":[{"type":"input_text","text":"{{{text}}}"}]}"""
            : $$$"""{"role":"user","content":[{"type":"input_text","text":"{{{text}}}"},{"type":"input_image","image_url":"{{{url}}}"}]}""";
        const string reply = """{"role":"assistant","content":[{"type":"output_text","text":"Done."}]}""";
        string Conversation(params string[] items) => $$$"""{"input":[{{{string.Join(",", items)}}}]}""";
        string ImageAt(string request, int item) =>
            JsonDocument.Parse(OutboundImages.Rewrite(Encoding.UTF8.GetBytes(request), new(), Ct))
                .RootElement.GetProperty("input")[item].GetProperty("content")[1].GetProperty("image_url").GetString()!;

        var resized = ImageAt(Conversation(User("Screenshot overview", first)), 0);
        Assert.NotEqual(first, resized);
        Assert.Equal(resized, ImageAt(Conversation(User("Screenshot overview", first), reply, User("Now fix the login page")), 0));
        Assert.Equal(resized, ImageAt(Conversation(User("Screenshot overview", first), reply,
            User(new string('x', 9000)), reply, User("Screenshot dashboard", second)), 0));

        // An image sent at full size stays at full size when a later message gives a cue.
        var later = Conversation(User("What is this?", second), reply, User("Screenshot overview", first));
        Assert.Equal(second, ImageAt(later, 0));
        Assert.NotEqual(first, ImageAt(later, 2));
    }

    [Fact]
    public void DecisionsSurviveChangedCuesAndToolsButDoNotLeakAcrossSessions()
    {
        var url = "data:image/png;base64," + Convert.ToBase64String(Fixture(true));
        var session = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        var login = Encoding.UTF8.GetBytes(Request(url, "Screenshot of the login dialog"));
        var logs = Encoding.UTF8.GetBytes(Request(url, "Screenshot of logs"));
        var tool = Encoding.UTF8.GetBytes(Request(url, extra: """,{"type":"computer_call_output"}"""));
        var resized = OutboundImages.Rewrite(login, new(), Ct, session);
        Assert.True(resized.Length < login.Length);
        Assert.True(OutboundImages.Rewrite(logs, new(), Ct, session).Length < logs.Length);
        Assert.True(OutboundImages.Rewrite(tool, new(), Ct, session).Length < tool.Length);
        Assert.Same(logs, OutboundImages.Rewrite(logs, new(), Ct, other));
        Assert.Same(login, OutboundImages.Rewrite(login, new(), Ct, other));
        var noCue = Encoding.UTF8.GetBytes(Request(url, "previewer"));
        Assert.Same(noCue, OutboundImages.Rewrite(noCue, new(), Ct));
    }

    [Fact]
    public void ToolAndAttachmentPathsAreStructural()
    {
        var data = Convert.ToBase64String(Fixture(true));
        string url = "data:image/png;base64," + data;
        foreach (string request in new[]
        {
            $$$"""{"input":[{"role":"user","content":"Screenshot overview"},{"type":"function_call_output","output":[{"type":"input_image","image_url":"{{{url}}}"}]}]}""",
            $$$"""{"messages":[{"role":"user","content":"Screenshot overview"},{"role":"tool","content":[{"type":"image_url","image_url":{"url":"{{{url}}}"}}]}]}""",
            $$$$"""{"messages":[{"role":"user","content":[{"type":"text","text":"Screenshot overview"},{"type":"tool_result","content":[{"type":"image","source":{"type":"base64","media_type":"image/png","data":"{{{{data}}}}"}}]}]}]}"""
        })
        {
            var body = Encoding.UTF8.GetBytes(request);
            Assert.True(OutboundImages.Rewrite(body, new(), Ct).Length < body.Length);
        }
    }
}
