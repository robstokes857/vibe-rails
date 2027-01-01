using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Xunit;

namespace Tests.Deployment;

/// <summary>
/// Static guards for the release supply chain (VIBE-195, VIBE-234): SHA-pinned workflow
/// actions, the release token's write scope, the draft-then-publish release, the signing
/// module the Setup signer imports, the installer checks release.yml runs on its signed
/// catalog, the assets deploy.ps1 requires, the installers' release-tag stamp and the URL
/// that serves them, PATH order on Unix and the BERT download hashes. release.yml runs only
/// on tags, so a normal test run catches these regressions before a release does.
/// </summary>
public sealed partial class ReleaseSupplyChainTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    private const string ReleaseInstallerUrl = "https://github.com/robstokes857/vibe-rails/releases/latest/download/install.";

    /// <summary>
    /// The ArtifactSigning module version that Azure/artifact-signing-action installs at each
    /// pinned commit (ARTIFACT_SIGNING_MODULE_VERSION in its action.yml). When the pin moves,
    /// read the new action.yml and add its pair here.
    /// </summary>
    private static readonly Dictionary<string, string> ArtifactSigningModuleByActionCommit = new(StringComparer.Ordinal)
    {
        ["c7ab2a863ab5f9a846ddb8265964877ef296ee82"] = "0.1.8", // v2.0.0
    };

    [Fact]
    public void WorkflowActions_ArePinnedToCommitShasWithAVersionComment()
    {
        var workflows = Directory.GetFiles(Path.Combine(RepositoryRoot, ".github", "workflows"), "*.yml");
        Assert.NotEmpty(workflows);

        var unpinned = new List<string>();
        foreach (var workflow in workflows)
        {
            var lines = File.ReadAllLines(workflow);
            for (var index = 0; index < lines.Length; index++)
            {
                var uses = UsesLine().Match(lines[index]);
                if (!uses.Success || uses.Groups["action"].Value.StartsWith("./", StringComparison.Ordinal))
                    continue;
                if (!PinnedAction().IsMatch(uses.Groups["action"].Value + uses.Groups["comment"].Value))
                    unpinned.Add($"{Path.GetFileName(workflow)}:{index + 1}: {lines[index].Trim()}");
            }
        }

        Assert.True(unpinned.Count == 0,
            "Pin each action to a full commit SHA followed by '# v<version>':\n" + string.Join('\n', unpinned));
    }

    [Fact]
    public void PackageReferences_NameExactVersions()
    {
        // The signed release build restores these on the runner that later signs. A floating
        // version (6.*) would compile whatever was published last into the release (VIBE-310).
        string[] projects = ["VibeRails", "VibeRails.Data.Sqlite", "VibeRails.Data.Abstractions", "TokenSaver", "MintLint", "PyBridge", "Pty.Net", "TerminalEmulator"];
        var floating = projects
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot, project), "*.csproj", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(path => Regex.Matches(File.ReadAllText(path), """<PackageReference\s[^>]*\bVersion\s*=\s*"([^"]*)"[^>]*>""")
                .Where(match => !Regex.IsMatch(match.Groups[1].Value, """^\d+(\.\d+){1,3}(-[0-9A-Za-z.\-]+)?$"""))
                .Select(match => $"{Path.GetRelativePath(RepositoryRoot, path)}: {match.Value}"))
            .ToArray();

        Assert.True(floating.Length == 0, "Pin an exact package version:\n" + string.Join("\n", floating));
    }

    [Fact]
    public void WorkflowMacOsRunners_DoNotUseRetiredImages()
    {
        var workflows = Directory.GetFiles(Path.Combine(RepositoryRoot, ".github", "workflows"), "*.yml");
        Assert.NotEmpty(workflows);

        foreach (var workflow in workflows)
        {
            var lines = File.ReadAllLines(workflow);
            for (var index = 0; index < lines.Length; index++)
            {
                var runner = MacOsRunner().Match(lines[index]);
                if (runner.Success)
                    Assert.True(int.Parse(runner.Groups["version"].Value) >= 15,
                        $"{Path.GetFileName(workflow)}:{index + 1}: macOS 14 and older runner images are retired; update every build and packaging job.");
            }
        }
    }

    [Fact]
    public void ReleaseWorkflow_GrantsWriteOnlyToTheUploadJob()
    {
        var workflow = ReadWithLf(".github/workflows/release.yml");

        Assert.Contains("\npermissions:\n  contents: read\n", workflow);
        var write = Assert.Single(WritePermission().Matches(workflow));
        var upload = workflow.IndexOf("\n  upload:\n", StringComparison.Ordinal);
        Assert.True(upload > 0, "release.yml has no upload job.");
        Assert.True(write.Index > upload, "The only write grant must belong to the upload job.");
        Assert.Equal("contents: write", write.Value);
    }

    [Fact]
    public void StudioPackagesUseVerifiedPayloadsAndOnlyTheExistingDraftUploaderPublishesThem()
    {
        var workflow = ReadWithLf(".github/workflows/release.yml");
        var start = workflow.IndexOf("\n  package_studio:\n", StringComparison.Ordinal);
        var end = workflow.IndexOf("\n  package_extension:\n", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var job = workflow[start..end];
        Assert.Contains("if: vars.RELEASE_VIBESTUDIO == 'true'", job);
        Assert.Contains("environment: release-signing", job);
        Assert.Contains("needs: build", job);
        Assert.Contains("name: publish-${{ matrix.rid }}", job);
        Assert.Contains("name: release-assets-studio-${{ matrix.rid }}", job);
        foreach (var rid in new[] { "linux-x64", "osx-arm64" })
            Assert.Contains("rid: " + rid, job);
        var install = job.IndexOf("npm --prefix vibestudio ci", StringComparison.Ordinal);
        var git = job.IndexOf("node vibestudio/build/prepare-git.mjs", StringComparison.Ordinal);
        Assert.True(install > 0 && git > install && job.IndexOf("secrets.", StringComparison.Ordinal) > git);
        Assert.DoesNotContain("gh release", job);
        Assert.Contains("xcrun stapler validate", job);
        Assert.Contains("package_studio_windows:\n    if: vars.RELEASE_VIBESTUDIO == 'true'\n    needs: build\n    uses: ./.github/workflows/studio-windows.yml", job);
        Assert.DoesNotContain("AZURE_", job, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secrets: inherit", job);
        Assert.Contains("needs.package_studio.result == 'success'", workflow);
        Assert.Contains("needs.package_studio_windows.result == 'success'", workflow);
        Assert.Contains("vars.RELEASE_VIBESTUDIO != 'true' && needs.package_studio.result == 'skipped'", workflow);
        Assert.Contains("needs.package_studio_windows.result == 'skipped'", workflow);
        Assert.Contains("--publish never", ReadWithLf("vibestudio/package.json"));
        var staging = ReadWithLf("vibestudio/build/collect-assets.mjs");
        foreach (var name in new[] { "latest.yml", ".blockmap", "latest-mac-arm64.json", ".deb", ".dmg", ".zip" })
            Assert.Contains(name, staging);
    }

    [Fact]
    public void StudioWindows_AzureCredentialsAreRestrictedToFreshSigningRunners()
    {
        var workflow = ReadWithLf(".github/workflows/studio-windows.yml");
        Assert.Contains("workflow_call:", workflow);
        Assert.DoesNotMatch(WritePermission(), workflow);
        Assert.DoesNotContain("gh release", workflow);
        Assert.Contains("name: publish-win-x64", workflow);
        Assert.Contains("name: release-assets-studio-setup", workflow);
        Assert.Contains("name: release-assets-studio-win-x64", workflow);
        Assert.Contains("Get-AuthenticodeSignature", workflow);
        Assert.Contains("Robert Stokes", workflow);

        // The two signers share the pinned Azure step via a YAML anchor. No
        // other step or job (including the global env) may receive a secret.
        var signingStep = workflow[workflow.IndexOf("      - &sign\n", StringComparison.Ordinal)..
            workflow.IndexOf("      - &verify\n", StringComparison.Ordinal)];
        Assert.Single(SigningActionPin().Matches(signingStep));
        Assert.Contains("azure-client-secret: ${{ secrets.AZURE_CLIENT_SECRET }}", signingStep);
        Assert.DoesNotContain("run:", signingStep);
        Assert.DoesNotContain("secrets", workflow.Replace(signingStep, "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);

        var jobs = Regex.Split(workflow[workflow.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"(?m)^  (?=\w+:$)").Skip(1).ToArray();
        Assert.Equal(5, jobs.Length);
        foreach (var job in jobs)
        {
            if (job.StartsWith("sign_", StringComparison.Ordinal))
            {
                Assert.Contains("runs-on: windows-latest", job);
                Assert.Contains("environment: release-signing", job);
                Assert.Matches(@"- [*&]sign\n", job);
                Assert.Matches(@"- [*&]verify\n", job);
                Assert.DoesNotMatch(@"(?i)checkout|\bnode\b|npm|electron-builder|\.ps1", job);
            }
            else
            {
                Assert.Contains("npm --prefix vibestudio", job);
                Assert.DoesNotContain("environment:", job);
                Assert.DoesNotMatch(@"- [*&]sign\n", job);
            }
        }
    }

    [Fact]
    public void ReleaseWorkflow_RunsInstallerChecksThatExistOnTheCatalogItSigns()
    {
        var workflow = ReadWithLf(".github/workflows/release.yml");
        var installer = ReadWithLf("Scripts/install.ps1");

        // release.yml dot-sources these from install.ps1 by name, and only a tag run would
        // notice a rename.
        var extracted = InstallerFunctionList().Match(workflow);
        Assert.True(extracted.Success, "release.yml no longer runs install.ps1's checks on the packaged archive.");
        var names = QuotedName().Matches(extracted.Groups["names"].Value).Select(match => match.Groups["name"].Value).ToList();
        Assert.Contains("Assert-PayloadMatchesCatalog", names);
        foreach (var name in names)
            Assert.Contains($"\nfunction {name} {{", installer);

        Assert.Contains("-CatalogFilePath \"release-assets/vb-${{ matrix.rid }}.cat\"", workflow);
        Assert.Contains("$CatalogAssetName = \"vb-win-x64.cat\"", installer);
    }

    [Fact]
    public void DeployScript_RequiresTheAssetsReleaseAddedForInstallers()
    {
        var deploy = ReadWithLf("deploy/deploy.ps1");

        // deploy.ps1's asset check is the last gate after a tag run; without these names it
        // reports a release green that Windows installs refuse or that has no stamped installer.
        foreach (var asset in new[] { "vb-win-x64.cat", "install.ps1", "install.sh",
                     "vscode-viberails-win32-x64-$version.vsix.sha256",
                     "vscode-viberails-linux-x64-$version.vsix.sha256",
                     "vscode-viberails-darwin-arm64-$version.vsix.sha256" })
            Assert.Contains($"        \"{asset}\"", deploy);
    }

    [Theory]
    [InlineData("Scripts/install.ps1", "$ReleaseTag = \"\"", "s/^\\$ReleaseTag = \"\"$/")]
    [InlineData("Scripts/install.sh", "RELEASE_TAG=\"\"", "s/^RELEASE_TAG=\"\"$/")]
    public void Installers_CarryTheEmptyReleaseTagThatReleaseStamps(string script, string emptyTag, string stampPattern)
    {
        var lines = ReadWithLf(script).Split('\n');
        Assert.Single(lines, line => line == emptyTag);
        Assert.Contains(stampPattern, ReadWithLf(".github/workflows/release.yml"));
    }

    [Fact]
    public void ReleaseWorkflow_PublishesTheReleaseOnlyAfterUploadingToADraft()
    {
        var workflow = ReadWithLf(".github/workflows/release.yml");

        // Immutable releases lock a published release's assets, so the release has to be
        // complete before it is published.
        var create = workflow.IndexOf("gh release create ", StringComparison.Ordinal);
        var upload = workflow.IndexOf("gh release upload ", StringComparison.Ordinal);
        var publish = Assert.Single(PublishRelease().Matches(workflow)).Index;
        Assert.True(create > 0 && create < upload && upload < publish,
            "release.yml must create the release, upload its assets and only then publish it.");
        var createCommand = workflow[create..workflow.IndexOf("\n          fi\n", create, StringComparison.Ordinal)];
        Assert.Matches(@"--draft\s", createCommand + "\n");
        Assert.Contains("--verify-tag", createCommand);
    }

    [Fact]
    public void InstallerSigner_ImportsTheModuleThePinnedSigningActionInstalls()
    {
        var workflow = ReadWithLf(".github/workflows/release.yml");

        Assert.DoesNotContain("trusted-signing-action", workflow, StringComparison.OrdinalIgnoreCase);
        var pins = SigningActionPin().Matches(workflow + "\n" + ReadWithLf(".github/workflows/studio-windows.yml"))
            .Select(match => match.Groups["sha"].Value).Distinct().ToList();
        Assert.NotEmpty(pins);
        var pin = Assert.Single(pins);
        Assert.True(ArtifactSigningModuleByActionCommit.TryGetValue(pin, out var moduleVersion),
            $"Azure/artifact-signing-action moved to {pin}. Read ARTIFACT_SIGNING_MODULE_VERSION in that commit's action.yml, " +
            "update the Import-Module version in deploy/installer/sign.ps1 to match, and add the pair to this test.");

        // Inno Setup signs the Setup EXE through sign.ps1, which imports the module the action
        // installed earlier in the job. A different version is not installed, so that signing fails.
        Assert.Contains($"\nImport-Module ArtifactSigning -RequiredVersion {moduleVersion}\n", ReadWithLf("deploy/installer/sign.ps1"));
    }

    [Theory]
    [InlineData("Scripts/README.md")]
    [InlineData("vscode-viberails/ABOUT.md")]
    [InlineData("VibeRails/Program.cs")]
    [InlineData("DESIGN_SYSTEM.html")]
    public void PublishedInstallCommands_FetchTheInstallerOfTheLatestRelease(string path)
    {
        var text = ReadWithLf(path);

        // The release copy is stamped with its tag and served from the release, not from a
        // mutable branch. The copies on main stay for the URL older versions print.
        Assert.Contains(ReleaseInstallerUrl + "ps1", text);
        Assert.Contains(ReleaseInstallerUrl + "sh", text);
        Assert.DoesNotContain("raw.githubusercontent.com/robstokes857/vibe-rails/main/Scripts/install.", text);
    }

    [Fact]
    public void InstallPs1_IsAsciiAndPrintsTheInstallShBanner()
    {
        // GitHub serves release assets as application/octet-stream, and Windows PowerShell
        // 5.1's irm decodes that as ISO-8859-1: any non-ASCII character in the stamped copy
        // arrives as mojibake, the banner's box-drawing characters as C1 control characters.
        var bytes = File.ReadAllBytes(Path.Combine(RepositoryRoot, "Scripts", "install.ps1"));
        var nonAscii = Array.FindIndex(bytes, value => value > 0x7F);
        Assert.True(nonAscii < 0, $"Scripts/install.ps1 has a non-ASCII byte at offset {nonAscii}.");

        var encoded = Base64Banner().Match(ReadWithLf("Scripts/install.ps1"));
        Assert.True(encoded.Success, "Scripts/install.ps1 no longer decodes its banner from Base64.");
        var banner = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
            string.Concat(QuotedBase64().Matches(encoded.Groups["parts"].Value).Select(match => match.Groups["chunk"].Value))));

        var shell = ReadWithLf("Scripts/install.sh").Split('\n').ToList();
        var start = shell.IndexOf("cat << 'EOF'");
        var end = shell.IndexOf("EOF", start + 1);
        Assert.True(start >= 0 && end > start, "Scripts/install.sh has no banner here-document.");
        Assert.Equal(string.Join('\n', shell.GetRange(start + 1, end - start - 1)), banner);
    }

    [Fact]
    public void InstallSh_AppendsTheInstallDirectoryToPath()
    {
        var script = ReadWithLf("Scripts/install.sh");

        Assert.Contains("local export_line='export PATH=\"$PATH:$HOME/.vibe_rails\"'", script);
        Assert.DoesNotContain(".vibe_rails:$PATH", script);
    }

    [Theory]
    [InlineData("Scripts/download-bert-model.ps1", "[string]$Ref = \"", "model.onnx.gz")]
    [InlineData("Scripts/download-bert-model.sh", "MODEL_REF=\"${MODEL_REF:-", "model.onnx.gz")]
    public void BertDownloadScripts_PinACommitAndTheCheckedInHashes(string script, string refPrefix, string modelArchive)
    {
        var text = ReadWithLf(script);

        var refLine = Assert.Single(text.Split('\n'), line => line.TrimStart().StartsWith(refPrefix, StringComparison.Ordinal));
        Assert.Matches(CommitSha(), refLine);

        var modelDirectory = Path.Combine(RepositoryRoot, "VibeRails", "Models", "BertV2");
        // The download is the git blob, which stores vocab.txt with LF even where a Windows
        // checkout has converted it to CRLF.
        var vocab = File.ReadAllBytes(Path.Combine(modelDirectory, "vocab.txt"));
        Assert.Contains(Sha256(WithLf(vocab)), text);
        Assert.Contains(Sha256(File.ReadAllBytes(Path.Combine(modelDirectory, modelArchive))), text);
        using var archive = File.OpenRead(Path.Combine(modelDirectory, modelArchive));
        using var gzip = new System.IO.Compression.GZipStream(archive, System.IO.Compression.CompressionMode.Decompress);
        Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(gzip)).ToLowerInvariant(), text);
    }

    /// <summary>
    /// The re-ranker scripts (VIBE-258) download from Hugging Face at a pinned revision, so they
    /// verify the upstream files: the uncompressed model the package's model.onnx.gz expands to,
    /// and the LF vocabulary. LICENSE.txt names the same revision.
    /// </summary>
    [Theory]
    [InlineData("Scripts/download-reranker-model.ps1", "[string]$Revision = \"")]
    [InlineData("Scripts/download-reranker-model.sh", "MODEL_REVISION=\"${MODEL_REVISION:-")]
    public void RerankerDownloadScripts_PinTheUpstreamRevisionAndTheCheckedInHashes(string script, string revisionPrefix)
    {
        var text = ReadWithLf(script);

        var revisionLine = Assert.Single(text.Split('\n'), line => line.TrimStart().StartsWith(revisionPrefix, StringComparison.Ordinal));
        var revision = CommitSha().Match(revisionLine);
        Assert.True(revision.Success, revisionLine);

        var modelDirectory = Path.Combine(RepositoryRoot, "VibeRails", "Models", "Reranker");
        Assert.Contains(revision.Value, File.ReadAllText(Path.Combine(modelDirectory, "LICENSE.txt")));
        Assert.Contains(Sha256(WithLf(File.ReadAllBytes(Path.Combine(modelDirectory, "vocab.txt")))), text);
        using var archive = File.OpenRead(Path.Combine(modelDirectory, "model.onnx.gz"));
        using var gzip = new System.IO.Compression.GZipStream(archive, System.IO.Compression.CompressionMode.Decompress);
        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(gzip)), text);
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] WithLf(byte[] bytes)
    {
        var result = new List<byte>(bytes.Length);
        for (var index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != '\r' || index + 1 == bytes.Length || bytes[index + 1] != '\n')
                result.Add(bytes[index]);
        }
        return [.. result];
    }

    private static string ReadWithLf(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot, relativePath)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VibeRails.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("VibeRails.slnx was not found above the test output directory.");
    }

    [GeneratedRegex(@"^\s*(?:-\s+)?uses:\s*(?<action>\S+)(?<comment>.*)$")]
    private static partial Regex UsesLine();

    [GeneratedRegex(@"^[\w.-]+/[\w./-]+@[0-9a-f]{40}\s+#\s*v\d[\w.-]*\s*$")]
    private static partial Regex PinnedAction();

    [GeneratedRegex(@"[\w-]+:\s*write\b")]
    private static partial Regex WritePermission();

    [GeneratedRegex(@"^\s*(?:-\s+)?(?:os|runs-on):\s*['""\[]?macos-(?<version>\d+)\b")]
    private static partial Regex MacOsRunner();

    [GeneratedRegex(@"\b[0-9a-f]{40}\b")]
    private static partial Regex CommitSha();

    [GeneratedRegex(@"foreach \(\$functionName in @\((?<names>[^)]*)\)\)")]
    private static partial Regex InstallerFunctionList();

    [GeneratedRegex(@"'(?<name>[\w-]+)'")]
    private static partial Regex QuotedName();

    [GeneratedRegex(@"\n\s*gh release edit ""\$tag"" --repo ""\$repo"" --draft=false\n")]
    private static partial Regex PublishRelease();

    [GeneratedRegex(@"uses:\s*[Aa]zure/artifact-signing-action@(?<sha>[0-9a-f]{40})\s")]
    private static partial Regex SigningActionPin();

    [GeneratedRegex(@"\$banner = \[System\.Text\.Encoding\]::UTF8\.GetString\(\[Convert\]::FromBase64String\(\((?<parts>.*?)\)\)\)", RegexOptions.Singleline)]
    private static partial Regex Base64Banner();

    [GeneratedRegex(@"'(?<chunk>[A-Za-z0-9+/=]+)'")]
    private static partial Regex QuotedBase64();
}
