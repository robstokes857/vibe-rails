using System.Text;
using System.Text.Json;
using VibeRails.Services.Board;
using VibeRails.Services.Board.Research;
using VibeRails.Services.Git;
using Xunit;

namespace Tests.Services.Board;

[Collection("ProcessEnvIsolation")]
public sealed class BoardResearchTextToolsTests : IDisposable
{
    // The Windows temp folder normally lives under protected AppData. Keep fixtures out of
    // hidden and protected directories so the production path policy applies unchanged.
    private static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Directory.CreateDirectory(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..",
            "board-text-test-" + Guid.NewGuid().ToString("N")))).FullName;
    private readonly string root = FixturePath();
    private readonly string project;
    private readonly BoardStore store;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public BoardResearchTextToolsTests()
    {
        project = Directory.CreateDirectory(Path.Join(root, "app")).FullName;
        store = new BoardStore($"Data Source={Path.Join(root, "board.db")};Pooling=False",
            $"Data Source={Path.Join(root, "state.db")};Pooling=False");
    }

    private async Task<(BoardResearchTools Tools, BoardCardRecord Card)> CreateAsync()
    {
        await store.EnsureDefaultColumnsAsync(project, Ct);
        var card = await store.CreateCardAsync(project, new(null, "Find the report", "Check the performance results.",
            null, "medium", null, [], false), Ct);
        var tools = new BoardResearchTools(store, null!, new("run", card, "test")) { Enhanced = true };
        return (tools, card);
    }

    private Task<string> Run(BoardResearchTools tools, string name, object args) =>
        tools.ExecuteAsync(new("call", name, JsonSerializer.Serialize(args)), Ct);

    [Fact]
    public async Task LargeSingleLineJsonIsSearchableByNameAndPagesByAttachmentId()
    {
        var (tools, card) = await CreateAsync();
        const string tail = @""",""lighthouseVersion"":""fixture"",""score"":0.75}";
        const string start = @"{""padding"":""";
        var json = start + new string('a', 927965 - start.Length - tail.Length) + tail;
        var item = (await store.AddAttachmentContentAsync(project, card.Id, "report.json", "application/octet-stream",
            Encoding.UTF8.GetBytes(json), Ct))!;
        var result = await Run(tools, "grep", new { attachment = "report.json", pattern = "LIGHTHOUSEVERSION", ignoreCase = true });
        Assert.Contains("match offset", result);
        Assert.Contains("score", result);
        Assert.True(result.Length <= 4000);
        var first = await Run(tools, "cat", new { attachment = item.Id, length = 20 });
        Assert.Contains("continue with offset 20", first);
        Assert.DoesNotContain("score", first);
        var last = await Run(tools, "cat", new { attachment = item.Id, offset = json.Length - tail.Length });
        Assert.Contains(tail, last);
        Assert.Contains("report.json", Assert.Single(tools.Sources));
        var (other, _) = await CreateAsync();
        Assert.DoesNotContain("padding", await Run(other, "cat", new { attachment = item.Id }));
        await store.AddAttachmentContentAsync(project, card.Id, "report.json", "text/plain", "ambiguous"u8.ToArray(), Ct);
        Assert.Contains("unavailable", await Run(tools, "cat", new { attachment = "report.json" }));
        Assert.Contains("padding", await Run(tools, "cat", new { attachment = item.Id }));
        await store.DeleteAttachmentAsync(project, card.Id, item.Id, Ct);
        Assert.DoesNotContain("padding", await Run(tools, "cat", new { attachment = item.Id }));
    }

    [Fact]
    public async Task ExpandedReadsAreAutomaticAfterNegotiationAndKeepProtectedFilesOutOfDiscovery()
    {
        var (tools, _) = await CreateAsync();
        var folder = Directory.CreateDirectory(Path.Join(root, "desktop")).FullName;
        var path = Path.Join(folder, "report-123.json");
        await File.WriteAllTextAsync(path, "local evidence", Ct);
        var partial = Path.Join(folder, "report-1");
        foreach (var name in new[] { ".report-1", "report-1.pem", "report-1-password.txt", "report-1.key" })
            await File.WriteAllTextAsync(Path.Join(folder, name), "denied", Ct);
        tools.Enhanced = false;
        Assert.DoesNotContain("report-123.json", await Run(tools, "find_files", new { query = partial, content = false }));
        Assert.Contains("not allowed", await Run(tools, "cat", new { path }));
        tools.Enhanced = true;
        Assert.Contains("local evidence", await Run(tools, "cat", new { path }));
        Assert.DoesNotContain(folder, Assert.Single(tools.Sources));
        var found = await Run(tools, "find_files", new { query = partial, content = false });
        Assert.Contains("report-123.json", found);
        Assert.DoesNotContain("password", found);
        Assert.DoesNotContain(".pem", found);
        Assert.DoesNotContain(".key", found);
        Assert.DoesNotContain(".report-1", found);
        Assert.DoesNotContain("local evidence", await Run(tools, "cat", new { path = "../desktop/report-123.json" }));
        Assert.DoesNotContain("local evidence", await Run(tools, "cat", new { path = Path.Join(project, "..", "desktop", "report-123.json") }));
    }

    [Fact]
    public async Task CatReadsWorkingFilesAndReadFileKeepsCommittedContents()
    {
        var (tools, _) = await CreateAsync();
        var view = Path.Join(project, "Index.cshtml");
        await File.WriteAllTextAsync(view, new string('x', 344_000) + "\nLighthouse control", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "package.json"), "package fixture", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "Credentials.cs"), "ApiKey = settings.ApiKey;", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "license"), "extensionless fixture", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "client-secret.json"), "protected fixture", Ct);
        await File.WriteAllTextAsync(Path.Join(project, ".private.json"), "hidden fixture", Ct);
        await File.WriteAllBytesAsync(Path.Join(project, "bytes.txt"), [0xff, 0x12], Ct);
        foreach (var args in new string[][] { ["init"], ["add", "."], ["-c", "core.hooksPath=", "-c", "user.name=Fixture",
            "-c", "user.email=fixture@example.invalid", "commit", "-m", "fixture"] })
            Assert.True((await GitCli.RunAsync(project, args, Ct)).Succeeded);
        await File.WriteAllTextAsync(view, "uncommitted fixture", Ct);
        var (legacy, _) = await CreateAsync();
        legacy.Enhanced = false;
        Assert.DoesNotContain("package fixture", await Run(legacy, "read_file", new { path = "package.json", startLine = 1 }));
        Assert.Contains("settings.ApiKey", await Run(legacy, "read_file", new { path = "Credentials.cs", startLine = 1 }));
        var discovered = await Run(tools, "find_files", new { query = ".json", content = false });
        Assert.Contains("package.json", discovered);
        Assert.DoesNotContain("client-secret.json", discovered);
        Assert.DoesNotContain(".private.json", discovered);
        Assert.Contains("@Index.cshtml:1", await Run(tools, "find_files", new { query = "uncommitted", content = true }));
        Assert.Contains("Lighthouse control", await Run(tools, "read_file", new { path = "Index.cshtml", startLine = 2 }));
        Assert.Contains("package fixture", await Run(tools, "cat", new { path = "package.json" }));
        Assert.Contains("extensionless fixture", await Run(tools, "cat", new { path = "license" }));
        Assert.Contains("unavailable", await Run(tools, "cat", new { path = "bytes.txt" }));
        var search = await Run(tools, "grep", new { pattern = "fixture", glob = "*.json" });
        Assert.Contains("package.json", search);
        Assert.DoesNotContain("protected", search);
        Assert.DoesNotContain("license", search);
        Assert.Contains("uncommitted fixture", await Run(tools, "cat", new { path = "Index.cshtml" }));
        Assert.Contains("Lighthouse control", await Run(tools, "read_file", new { path = "Index.cshtml", startLine = 2 }));
    }

    [Fact]
    public async Task GrepSupportsRangesContextRegexAndProjectGlobsAndRejectsUnsupportedOptions()
    {
        var (tools, _) = await CreateAsync();
        const string path = "sample.cs";
        await File.WriteAllTextAsync(Path.Join(project, path), "thing1\nbefore\nThing2\nafter\nthing3", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "other.md"), "thing4", Ct);
        var result = await Run(tools, "inspect_text", new { path, pattern = @"thing\d", startLine = 2, endLine = 4,
            regex = true, ignoreCase = true, context = 1, attachment = (string?)null });
        Assert.Contains("2: before\n3: Thing2\n4: after", result);
        Assert.DoesNotContain("thing1", result);
        Assert.DoesNotContain("thing3", result);
        var grep = await Run(tools, "grep", new { glob = "*.cs", pattern = "thing" });
        Assert.Contains("sample.cs", grep);
        Assert.Contains("thing1", grep);
        Assert.DoesNotContain("Thing2", grep);
        Assert.DoesNotContain("thing4", grep);
        Assert.Contains("2: bef", await Run(tools, "cat", new { path, offset = 7, length = 3 }));
        Assert.Contains("not allowed", await Run(tools, "grep", new { path, pattern = "thing", command = "anything" }));
        Assert.DoesNotContain("thing1", await Run(tools, "grep", new { path, pattern = "(?<=a).+", regex = true }));
        Assert.DoesNotContain("thing1", await Run(tools, "cat", new { path, length = int.MaxValue }));
        Assert.DoesNotContain("thing1", await tools.ExecuteAsync(new("dup", "cat", """{"path":"a","path":"sample.cs"}"""), Ct));
    }

    [Theory]
    [InlineData(".hidden")]
    [InlineData(".env.production")]
    [InlineData("prod.env")]
    [InlineData(".aws/credentials")]
    [InlineData(".azure/config")]
    [InlineData("AzureProfile.json")]
    [InlineData("msal_token_cache.bin")]
    [InlineData("application_default_credentials.json")]
    [InlineData("service-account.json")]
    [InlineData("gcp-service-account.json")]
    [InlineData("aws-credentials.csv")]
    [InlineData("client_secret_fixture.json")]
    [InlineData("gcloud/configurations/config_default")]
    [InlineData(".ssh/id_rsa")]
    [InlineData("User Data/Default/report.txt")]
    [InlineData("AppData/Local/Temp/report.txt")]
    [InlineData("Firefox/logins.json")]
    [InlineData("My-Private_Key.pem")]
    [InlineData("connection-strings.json")]
    [InlineData("api-keys.yml")]
    [InlineData("api.key.txt")]
    [InlineData("private.key.report.txt")]
    [InlineData("auth.token.json")]
    [InlineData("passwords.json")]
    [InlineData("clientSecret.md")]
    public async Task ProtectedNamesNeverReturnText(string name)
    {
        var (tools, card) = await CreateAsync();
        var path = Path.Join(project, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "must stay private", Ct);
        Assert.False(BoardResearchTools.AllowedPath(name, true));
        Assert.DoesNotContain("must stay private", await Run(tools, "cat", new { path }));
        Assert.DoesNotContain("must stay private", await Run(tools, "grep", new { pattern = "private" }));
        if (!name.Contains('/'))
        {
            var file = (await store.AddAttachmentContentAsync(project, card.Id, name, "text/plain", "must stay private"u8.ToArray(), Ct))!;
            Assert.DoesNotContain("must stay private", await Run(tools, "cat", new { attachment = file.Id }));
        }
        Assert.Empty(tools.Sources);
    }

    [Fact]
    public async Task RefusesLinksToFilesAndDirectoriesAsWellAsHiddenAttributes()
    {
        var (tools, _) = await CreateAsync();
        var privateFolder = Directory.CreateDirectory(Path.Join(root, ".private")).FullName;
        string path = Path.Join(privateFolder, "report.txt");
        await File.WriteAllTextAsync(path, "off limits", Ct);
        if (OperatingSystem.IsWindows())
        {
            var hidden = Path.Join(project, "hidden.txt");
            await File.WriteAllTextAsync(hidden, "off limits", Ct);
            File.SetAttributes(hidden, FileAttributes.Hidden);
            Assert.DoesNotContain("off limits", await Run(tools, "cat", new { path = hidden }));
        }
        try
        {
            File.CreateSymbolicLink(Path.Join(project, "file.txt"), path);
            Directory.CreateSymbolicLink(Path.Join(project, "docs"), privateFolder);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        { return; } // Windows developer mode or create-link rights may be unavailable.
        Assert.DoesNotContain("off limits", await Run(tools, "cat", new { path = "file.txt" }));
        Assert.DoesNotContain("off limits", await Run(tools, "cat", new { path = "docs/report.txt" }));
        Assert.DoesNotContain("off limits", await Run(tools, "grep", new { pattern = "off" }));
    }

    [Fact]
    public void OnlyLocalCloudReparseTagsAreAccepted()
    {
        const FileAttributes reparse = FileAttributes.ReparsePoint;
        Assert.True(BoardResearchLocalFiles.IsAvailableCloudFile(reparse | FileAttributes.Archive, 0x9000001A));
        Assert.True(BoardResearchLocalFiles.IsAvailableCloudFile(reparse | FileAttributes.Directory, 0x9000F01A));
        Assert.False(BoardResearchLocalFiles.IsAvailableCloudFile(reparse, 0xA000000C)); // symbolic link
        Assert.False(BoardResearchLocalFiles.IsAvailableCloudFile(reparse, 0xA0000003)); // junction
        Assert.False(BoardResearchLocalFiles.IsAvailableCloudFile(reparse, 0x9000001B));
        foreach (var blocked in new[] { FileAttributes.Hidden, FileAttributes.System, FileAttributes.Offline,
            (FileAttributes)0x00040000, (FileAttributes)0x00400000 })
            Assert.False(BoardResearchLocalFiles.IsAvailableCloudFile(reparse | blocked, 0x9000001A));
    }

    [Fact]
    public void ContentDetectionAcceptsUnicodeTextAndRejectsBinaryAndKeyMaterial()
    {
        foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32 })
            Assert.Equal("Welcome ✓", BoardResearchTools.DecodeText([.. encoding.GetPreamble(), .. encoding.GetBytes("Welcome ✓")]));
        Assert.Null(BoardResearchTools.DecodeText([0xFF, 0xFF]));
        Assert.Null(BoardResearchTools.DecodeText("ok\0binary"u8.ToArray()));
        Assert.Null(BoardResearchTools.DecodeText("%PDF-1.7"u8.ToArray()));
        Assert.Null(BoardResearchTools.DecodeText("-----BEGIN PRIVATE KEY-----"u8.ToArray()));
        foreach (var text in new[] { """{"ApiKey":"fixture"}""", "Server=test;Password=fixture", "Authorization: Bearer fixture",
            "Password reset instructions", "const auth_token = getToken();", "ApiKey = settings.ApiKey", "AccessToken = null" })
            Assert.Equal(text, BoardResearchTools.DecodeText(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public async Task NormalAuthenticationCodeAndDocsCanBeReviewedForHardcodedCredentials()
    {
        var (tools, _) = await CreateAsync();
        foreach (var path in new[] { "Auth/Token.cs", "Credentials.cs", "token.md", "api-key-setup.md", "secret-santa.txt", "PasswordHasher.cs" })
        {
            var full = Path.Join(project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            const string code = "const connection = 'Server=test;Password=fixture';";
            await File.WriteAllTextAsync(full, code, Ct);
            Assert.Contains(code, await Run(tools, "cat", new { path }));
        }
    }

    [Fact]
    public async Task CloudSettingsAtCustomLocationsAreNotDiscoveredOrRead()
    {
        var (tools, _) = await CreateAsync();
        var folder = Directory.CreateDirectory(Path.Combine(project, "fixture")).FullName;
        var report = Path.Combine(folder, "report.json");
        await File.WriteAllTextAsync(report, "protected fixture", Ct);
        foreach (var variable in new[] { "AWS_CONFIG_FILE", "GOOGLE_APPLICATION_CREDENTIALS", "AZURE_CONFIG_DIR" })
        {
            var previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, variable == "AZURE_CONFIG_DIR" ? folder : report);
                Assert.DoesNotContain("protected fixture", await Run(tools, "cat", new { path = "fixture/report.json" }));
                Assert.DoesNotContain("report.json", await Run(tools, "find_files", new { query = report, content = false }));
            }
            finally { Environment.SetEnvironmentVariable(variable, previous); }
        }
    }

    [Fact]
    public async Task IgnoreFilesOutsideRepositoriesRespectNegatedRulesWithoutCreatingARepository()
    {
        var temp = Directory.CreateTempSubdirectory("board-standalone-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(temp.FullName, ".gitignore"), "*.json\n!report.json\n", Ct);
            var allowed = Path.Combine(temp.FullName, "report.json");
            var blocked = Path.Combine(temp.FullName, "other.json");
            var paths = await BoardResearchFileAccess.VisibleAsync([allowed, blocked], Ct);
            Assert.Equal(allowed, Assert.Single(paths));
            var checkout = temp.CreateSubdirectory("checkout").FullName;
            Assert.True((await GitCli.RunAsync(checkout, ["init", "--template="], Ct)).Succeeded);
            var nested = Path.Combine(checkout, "report.json");
            await File.WriteAllTextAsync(nested, "nested report", Ct);
            Assert.Contains(nested, await BoardResearchFileAccess.VisibleAsync([nested], Ct));
            await File.AppendAllTextAsync(Path.Combine(temp.FullName, ".gitignore"), "checkout/\n", Ct);
            Assert.Empty(await BoardResearchFileAccess.VisibleAsync([nested], Ct));
            Assert.False(Directory.Exists(Path.Combine(temp.FullName, ".git")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task AnAbsolutePathInAnotherProjectUsesThatProjectsExclusionsAndFailsClosed()
    {
        var (tools, _) = await CreateAsync();
        var other = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        Assert.True((await GitCli.RunAsync(other, ["init"], Ct)).Succeeded);
        var path = Path.Combine(other, "report.txt");
        await File.WriteAllTextAsync(path, "external evidence", Ct);
        Assert.Contains("external evidence", await Run(tools, "cat", new { path }));
        await File.WriteAllTextAsync(Path.Combine(other, ".gitignore"), "report.txt\n", Ct);
        Assert.DoesNotContain("external evidence", await Run(tools, "cat", new { path }));
        Assert.DoesNotContain("report.txt", await Run(tools, "find_files", new { query = path, content = false }));
        var broken = Directory.CreateDirectory(Path.Combine(root, "broken")).FullName;
        await File.WriteAllTextAsync(Path.Combine(broken, ".git"), "invalid repository", Ct);
        var missing = Path.Combine(broken, "report.txt");
        await File.WriteAllTextAsync(missing, "external evidence", Ct);
        Assert.DoesNotContain("external evidence", await Run(tools, "cat", new { path = missing }));
    }

    [Fact]
    public async Task GitExclusionsApplyToWorkingAndCommittedReadsEvenAfterAnEarlierRead()
    {
        var (tools, _) = await CreateAsync();
        var path = Path.Combine(project, "tracked.txt");
        await File.WriteAllTextAsync(path, "sensitive fixture", Ct);
        foreach (var args in new string[][] { ["init"], ["add", "tracked.txt"], ["-c", "core.hooksPath=", "-c", "user.name=Fixture",
            "-c", "user.email=fixture@example.invalid", "commit", "-m", "fixture"] })
            Assert.True((await GitCli.RunAsync(project, args, Ct)).Succeeded);
        var committed = new { path = "tracked.txt", startLine = 1 };
        Assert.Contains("sensitive fixture", await Run(tools, "read_file", committed));
        await File.WriteAllTextAsync(Path.Join(project, ".gitignore"), "tracked.txt\nblocked/\n*.log\n!public.log\n", Ct);
        await File.WriteAllTextAsync(Path.Join(project, ".git", "info", "exclude"), "excluded.txt\n", Ct);
        Directory.CreateDirectory(Path.Combine(project, "blocked"));
        Directory.CreateDirectory(Path.Combine(project, "reports"));
        await File.WriteAllTextAsync(Path.Join(project, "reports", ".gitignore"), "*\n!visible.txt\n", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "public.log"), "allowed", Ct);
        await File.WriteAllTextAsync(Path.Join(project, "reports", "visible.txt"), "allowed", Ct);
        foreach (var name in new[] { "tracked.txt", "blocked/notes.txt", "private.log", "excluded.txt", "reports/my report.txt" })
        {
            var full = Path.Join(project, name);
            await File.WriteAllTextAsync(full, "sensitive fixture", Ct);
            Assert.DoesNotContain("sensitive", await Run(tools, "cat", new { path = name }));
            Assert.DoesNotContain("sensitive", await Run(tools, "inspect_text", new { path = full }));
            Assert.DoesNotContain("sensitive", await Run(tools, "grep", new { path = full, pattern = "fixture" }));
        }
        Assert.Contains("allowed", await Run(tools, "cat", new { path = "public.log" }));
        Assert.DoesNotContain("sensitive", await Run(tools, "grep", new { pattern = "fixture" }));
        var found = await Run(tools, "find_files", new { query = ".txt", content = true });
        Assert.Contains("visible.txt", found);
        foreach (var name in new[] { "tracked.txt", "notes.txt", "excluded.txt", "my report.txt" }) Assert.DoesNotContain(name, found);
        Assert.DoesNotContain("sensitive", await Run(tools, "read_file", committed));
        tools.Enhanced = false;
        Assert.DoesNotContain("tracked.txt", await Run(tools, "find_files", new { query = ".txt", content = false }));
        Assert.DoesNotContain("sensitive", await Run(tools, "read_file", committed));
    }

    public void Dispose()
    {
        var git = Path.Combine(project, ".git");
        if (OperatingSystem.IsWindows() && Directory.Exists(git))
            foreach (var file in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }
}
