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
