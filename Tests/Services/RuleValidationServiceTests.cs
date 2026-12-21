using Moq;
using VibeRails.Services;
using Xunit;

namespace Tests.Services
{
    public class RuleValidationServiceTests
    {
        private readonly RuleValidationService _service = new(
            new RulesService(),
            Mock.Of<IAgentFileService>(), Moq.Mock.Of<VibeRails.Services.GitPreflight.IGitWorkingTreeSnapshotProvider>());

        [Theory]
        [InlineData("Cyclomatic complexity < 20")]
        [InlineData("Log file changes > 5 lines")]
        public async Task ValidationRefusesLargeAndEscapingFiles(string rule)
        {
            var ct = TestContext.Current.CancellationToken;
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var root = directory.CreateSubdirectory("project").FullName;
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "outside.cs"), "hello", ct);
                using (var stream = File.Create(Path.Combine(root, "large.cs"))) stream.SetLength(5 * 1024 * 1024 + 1);
                foreach (var path in new[] { "large.cs", "../outside.cs" })
                {
                    var results = await _service.ValidateAsync([path], [new(rule, Enforcement.STOP)], root, ct);
                    var result = Assert.Single(results.Results);
                    Assert.False(result.Passed);
                    Assert.Contains(path == "large.cs" ? "5 MiB" : "regular file", result.Message);
                }
            }
            finally { directory.Delete(true); }
        }

        [Fact]
        public async Task DocumentationIsParsedOncePerSourceAndValidation()
        {
            var agents = new Mock<IAgentFileService>();
            var source = Path.GetFullPath("vc.rules.md");
            agents.Setup(a => a.GetDocumentedFilesAsync(source, It.IsAny<CancellationToken>())).ReturnsAsync([]);
            var service = new RuleValidationService(new RulesService(), agents.Object,
                Mock.Of<VibeRails.Services.GitPreflight.IGitWorkingTreeSnapshotProvider>());
            await service.ValidateWithSourceAsync(["vc.rules.md"],
                [new(new("Log all file changes", Enforcement.STOP), source),
                 new(new("Log file changes > 5 lines", Enforcement.STOP), source)],
                Path.GetDirectoryName(source)!, TestContext.Current.CancellationToken);
            agents.Verify(a => a.GetDocumentedFilesAsync(source, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task ValidateAsync_FailsCoverageRule_WhenCodeFileHasNoMatchingTest()
        {
            var result = await _service.ValidateAsync(
                ["src/PaymentService.cs"],
                [new RuleWithEnforcement("Require test coverage minimum 80%", Enforcement.COMMIT)],
                "/repo",
                TestContext.Current.CancellationToken);

            var validation = Assert.Single(result.Results);
            Assert.False(validation.Passed);
            Assert.Equal(Enforcement.COMMIT, validation.Enforcement);
            Assert.Contains("80", validation.Message);
            Assert.Equal(["src/PaymentService.cs"], validation.AffectedFiles);
        }

        [Fact]
        public async Task ValidateAsync_PassesCoverageRule_WhenMatchingTestIsIncluded()
        {
            var result = await _service.ValidateAsync(
                ["src/PaymentService.cs", "tests/PaymentServiceTests.cs"],
                [new RuleWithEnforcement("Require test coverage minimum 80%", Enforcement.COMMIT)],
                "/repo",
                TestContext.Current.CancellationToken);

            var validation = Assert.Single(result.Results);
            Assert.True(validation.Passed);
            Assert.Null(validation.AffectedFiles);
        }

        [Fact]
        public async Task ValidateWithSourceAsync_FileLockUsesTheAgentDirectoryAsItsBase()
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "rule-validation-locks"));
            var source = Path.Combine(root, "nested", "vc.rules.md");

            var result = await _service.ValidateWithSourceAsync(
                ["nested/config/settings.json", "outside.txt"],
                [new RuleWithSource(
                    new RuleWithEnforcement("File Lock('config/settings.json')", Enforcement.STOP),
                    source)],
                root,
                TestContext.Current.CancellationToken);

            var validation = Assert.Single(result.Results);
            Assert.False(validation.Passed);
            Assert.Equal(["nested/config/settings.json"], validation.AffectedFiles);
        }

        [Fact]
        public async Task ValidateWithSourceAsync_LogAllChangesExemptsOnlyItsDeclaringFile()
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "rule-documentation-tests"));
            var source = Path.Combine(root, "nested", "vc.rules.md");
            var agents = new Mock<IAgentFileService>();
            agents.Setup(x => x.GetDocumentedFilesAsync(source, It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            var service = new RuleValidationService(new RulesService(), agents.Object, Moq.Mock.Of<VibeRails.Services.GitPreflight.IGitWorkingTreeSnapshotProvider>());

            var result = await service.ValidateWithSourceAsync(
                ["nested/vc.rules.md", "nested/child/vc.rules.md", "nested/app.cs", "outside.txt"],
                [new RuleWithSource(new RuleWithEnforcement("Log all file changes", Enforcement.STOP), source)],
                root,
                TestContext.Current.CancellationToken);

            var validation = Assert.Single(result.Results);
            Assert.False(validation.Passed);
            Assert.Equal(["nested/child/vc.rules.md", "nested/app.cs"], validation.AffectedFiles);
        }

        [Theory]
        [InlineData("Log all file changes")]
        [InlineData("Log file changes > 5 lines")]
        [InlineData("Log file changes > 10 lines")]
        public async Task ValidateWithSourceAsync_DocumentationRulesPassWhenOnlyTheirOwnFileChanges(string ruleText)
        {
            var root = Path.Combine(Path.GetTempPath(), $"rule-documentation-{Guid.NewGuid():N}");
            var source = Path.Combine(root, "vc.rules.md");
            Directory.CreateDirectory(root);
            try
            {
                await File.WriteAllLinesAsync(source, Enumerable.Repeat("Policy notes", 20), TestContext.Current.CancellationToken);
                var agents = new Mock<IAgentFileService>();
                agents.Setup(x => x.GetDocumentedFilesAsync(source, It.IsAny<CancellationToken>()))
                    .ReturnsAsync([]);
                var service = new RuleValidationService(new RulesService(), agents.Object, Moq.Mock.Of<VibeRails.Services.GitPreflight.IGitWorkingTreeSnapshotProvider>());

                var result = await service.ValidateWithSourceAsync(
                    ["./vc.rules.md"],
                    [new RuleWithSource(new RuleWithEnforcement(ruleText, Enforcement.STOP), source)],
                    root,
                    TestContext.Current.CancellationToken);

                Assert.True(Assert.Single(result.Results).Passed);
            }
            finally
            {
                File.Delete(source);
                Directory.Delete(root);
            }
        }

        [Fact]
        public async Task ValidateWithSourceAsync_DirectoryLockIsPathBoundaryAware()
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "rule-validation-locks"));
            var source = Path.Combine(root, "vc.rules.md");

            var result = await _service.ValidateWithSourceAsync(
                ["locked-old/file.txt"],
                [new RuleWithSource(
                    new RuleWithEnforcement("Directory Lock('locked')", Enforcement.STOP),
                    source)],
                root,
                TestContext.Current.CancellationToken);

            Assert.True(Assert.Single(result.Results).Passed);
        }
    }
}
