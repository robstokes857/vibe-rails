using VibeRails.Services;
using Xunit;

namespace Tests.ParserTests;

public class LlmParserTests
{
    private readonly LlmParser _parser = new();

    [Fact]
    public void Parse_ReturnsMatchingEnum_ForKnownValue()
    {
        var result = _parser.Parse(" codex ");

        Assert.Equal(LLM.Codex, result);
    }

    [Fact]
    public void Parse_ReturnsShell_ForShellValue()
    {
        var result = _parser.Parse("shell");

        Assert.Equal(LLM.Shell, result);
    }

    [Fact]
    public void Parse_ReturnsNotSet_ForUnknownValue()
    {
        var result = _parser.Parse("unknown");

        Assert.Equal(LLM.NotSet, result);
    }

    [Fact]
    public void Parse_ReturnsGlm52_ForGlm52String()
    {
        // C# enum names can't contain hyphens/periods, so "glm-5.2" can't round-trip
        // through Enum.TryParse. LlmParser special-cases it via SpecialCaseMap.
        var result = _parser.Parse("glm-5.2");

        Assert.Equal(LLM.Glm52, result);
    }

    [Fact]
    public void Parse_ReturnsGrok46_ForGrokString()
    {
        var result = _parser.Parse("grok");

        Assert.Equal(LLM.Grok46, result);
    }

    [Fact]
    public void Parse_ReturnsGlm53_ForGlm53String()
    {
        var result = _parser.Parse("glm-5.3");

        Assert.Equal(LLM.Glm53, result);
    }

    [Fact]
    public void Parse_ReturnsGlm54_ForGlm54String()
    {
        var result = _parser.Parse("glm-5.4");

        Assert.Equal(LLM.Glm54, result);
    }

    [Fact]
    public void Parse_ReturnsDeepSeekV4Pro_ForDeepSeekV4ProString()
    {
        var result = _parser.Parse("deepseek-v4-pro");

        Assert.Equal(LLM.DeepSeekV4Pro, result);
    }

    [Fact]
    public void Parse_ReturnsKimiK3_ForKimiK3String()
    {
        var result = _parser.Parse("kimi-k3");

        Assert.Equal(LLM.KimiK3, result);
    }

    [Theory]
    [InlineData("GLM-5.2")]
    [InlineData("Glm-5.2")]
    [InlineData(" glm-5.2 ")]
    public void Parse_HandlesGlm52CaseInsensitiveAndWhitespace(string input)
    {
        var result = _parser.Parse(input);

        Assert.Equal(LLM.Glm52, result);
    }

    [Theory]
    [InlineData("GROK")]
    [InlineData("Grok")]
    [InlineData(" grok ")]
    [InlineData("grok-4.6")]
    [InlineData("GROK-4.6")]
    public void Parse_HandlesGrok46CaseInsensitiveAndWhitespace(string input)
    {
        var result = _parser.Parse(input);

        Assert.Equal(LLM.Grok46, result);
    }

    [Theory]
    [InlineData("GLM-5.3")]
    [InlineData("Glm-5.3")]
    [InlineData(" glm-5.3 ")]
    public void Parse_HandlesGlm53CaseInsensitiveAndWhitespace(string input)
    {
        var result = _parser.Parse(input);

        Assert.Equal(LLM.Glm53, result);
    }

    [Theory]
    [InlineData("GLM-5.4")]
    [InlineData("Glm-5.4")]
    [InlineData(" glm-5.4 ")]
    public void Parse_HandlesGlm54CaseInsensitiveAndWhitespace(string input)
    {
        var result = _parser.Parse(input);

        Assert.Equal(LLM.Glm54, result);
    }

    [Theory]
    [InlineData("DEEPSEEK-V4-PRO")]
    [InlineData("DeepSeek-V4-Pro")]
    [InlineData(" deepseek-v4-pro ")]
    public void Parse_HandlesDeepSeekV4ProCaseInsensitiveAndWhitespace(string input)
    {
        var result = _parser.Parse(input);

        Assert.Equal(LLM.DeepSeekV4Pro, result);
    }

    [Theory]
    [InlineData("KIMI-K3")]
    [InlineData("Kimi-K3")]
    [InlineData(" kimi-k3 ")]
    public void Parse_HandlesKimiK3CaseInsensitiveAndWhitespace(string input)
    {
        var result = _parser.Parse(input);

        Assert.Equal(LLM.KimiK3, result);
    }

    [Fact]
    public void Normalize_ReturnsWireFormat_ForGlm52()
    {
        // Normalize must return "glm-5.2" (not "Glm52") so the wire format callers
        // expect is preserved through the round-trip.
        var result = _parser.Normalize("glm-5.2");

        Assert.Equal("glm-5.2", result);
    }

    [Fact]
    public void Normalize_ReturnsWireFormat_ForGrok46()
    {
        Assert.Equal("grok", _parser.Normalize("grok"));
        Assert.Equal("grok", _parser.Normalize("grok-4.6"));
    }

    [Fact]
    public void Normalize_ReturnsWireFormat_ForGlm53()
    {
        var result = _parser.Normalize("glm-5.3");

        Assert.Equal("glm-5.3", result);
    }

    [Fact]
    public void Normalize_ReturnsWireFormat_ForGlm54()
    {
        var result = _parser.Normalize("glm-5.4");

        Assert.Equal("glm-5.4", result);
    }

    [Fact]
    public void Glm54IsAppendedSoStoredIntegersDoNotMove()
    {
        // The LLM integer is stored in the databases. A new CLI is appended, never inserted.
        Assert.Equal(9, (int)LLM.Glm53);
        Assert.Equal(10, (int)LLM.DeepSeekV4Pro);
        Assert.Equal(11, (int)LLM.KimiK3);
        Assert.Equal(12, (int)LLM.Glm54);
    }

    [Fact]
    public void Normalize_ReturnsWireFormat_ForDeepSeekV4Pro()
    {
        var result = _parser.Normalize("deepseek-v4-pro");

        Assert.Equal("deepseek-v4-pro", result);
    }

    [Fact]
    public void Normalize_ReturnsWireFormat_ForKimiK3()
    {
        var result = _parser.Normalize("kimi-k3");

        Assert.Equal("kimi-k3", result);
    }

    [Fact]
    public void Normalize_ReturnsCanonicalEnumName_ForKnownValue()
    {
        var result = _parser.Normalize(" claude ");

        Assert.Equal("Claude", result);
    }

    [Fact]
    public void Normalize_ReturnsEmptyString_ForUnknownValue()
    {
        var result = _parser.Normalize("unknown");

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void All_ExcludesNotSet()
    {
        Assert.DoesNotContain(LLM.NotSet, _parser.All);
        Assert.Contains(LLM.Codex, _parser.All);
        Assert.Contains(LLM.Claude, _parser.All);
        Assert.Contains(LLM.Antigravity, _parser.All);
        Assert.Contains(LLM.Copilot, _parser.All);
        Assert.Contains(LLM.OpenCode, _parser.All);
        Assert.Contains(LLM.Glm52, _parser.All);
        Assert.Contains(LLM.Grok46, _parser.All);
        Assert.Contains(LLM.Glm53, _parser.All);
        Assert.Contains(LLM.Glm54, _parser.All);
        Assert.Contains(LLM.DeepSeekV4Pro, _parser.All);
        Assert.Contains(LLM.KimiK3, _parser.All);
    }

    [Theory]
    [InlineData(LLM.Glm52, "glm-5.2")]
    [InlineData(LLM.Grok46, "grok")]
    [InlineData(LLM.Glm53, "glm-5.3")]
    [InlineData(LLM.Glm54, "glm-5.4")]
    [InlineData(LLM.DeepSeekV4Pro, "deepseek-v4-pro")]
    [InlineData(LLM.KimiK3, "kimi-k3")]
    [InlineData(LLM.Claude, "Claude")]
    [InlineData(LLM.Codex, "Codex")]
    public void ToWireName_ReturnsWireFormat_ForEnumValue(LLM llm, string expected)
    {
        // Outbound boundaries persist session Cli, the environments API, etc. through ToWireName /
        // Normalize(LLM); both must emit the hyphenated wire name for the pseudo-CLIs, not "Glm52".
        Assert.Equal(expected, LlmParser.ToWireName(llm));
        Assert.Equal(expected, _parser.Normalize(llm));
    }

    [Fact]
    public void WireName_RoundTripsForEveryLlm()
    {
        // Regression guard for the enum-name/wire-name divergence (the Antigravity bug class): every
        // outbound wire name must Parse back to the same enum. A future pseudo-CLI that adds a
        // hyphenated wire name without a SpecialCaseMap reverse entry would fail here.
        foreach (var llm in _parser.All)
        {
            var wire = LlmParser.ToWireName(llm);
            Assert.Equal(llm, _parser.Parse(wire));
        }
    }
}
