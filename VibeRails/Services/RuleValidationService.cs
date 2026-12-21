using VibeRails.Services.VCA;
using VibeRails.Services.GitPreflight;

namespace VibeRails.Services
{
    public interface IRuleValidationService
    {
        Task<ValidationResultSet> ValidateAsync(
            List<string> files,
            List<RuleWithEnforcement> rules,
            string rootPath,
            CancellationToken cancellationToken);

        Task<ValidationResultSet> ValidateWithSourceAsync(
            List<string> files,
            List<RuleWithSource> rulesWithSource,
            string rootPath,
            CancellationToken cancellationToken);
    }

    public record RuleWithSource(RuleWithEnforcement Rule, string SourceFile);

    public record ValidationResult(
        string RuleName,
        Enforcement Enforcement,
        bool Passed,
        string? Message = null,
        List<string>? AffectedFiles = null);

    public record ValidationResultSet(List<ValidationResult> Results);

    public class RuleValidationService : IRuleValidationService
    {
        private readonly IRulesService _rulesService;
        private readonly IAgentFileService _agentFileService;
        private readonly IGitWorkingTreeSnapshotProvider _snapshotProvider;
        private readonly VibeRails.Services.Board.CodeQualityExemptionService? _exemptions;

        public RuleValidationService(IRulesService rulesService, IAgentFileService agentFileService,
            IGitWorkingTreeSnapshotProvider snapshotProvider, VibeRails.Services.Board.CodeQualityExemptionService? exemptions = null)
        {
            _rulesService = rulesService;
            _agentFileService = agentFileService;
            _snapshotProvider = snapshotProvider;
            _exemptions = exemptions;
        }

        public async Task<ValidationResultSet> ValidateAsync(
            List<string> files,
            List<RuleWithEnforcement> rules,
            string rootPath,
            CancellationToken cancellationToken)
        {
            var results = new List<ValidationResult>();
            Task<GitStagedSnapshot>? qualitySnapshot = null;
            var inputs = new ValidationInputs(rootPath, _agentFileService);

            foreach (var rule in rules)
            {
                if (CodeQualityRule.LooksLike(rule.RuleText))
                {
                    results.Add(await ValidateCodeQualityAsync(rule, files, rootPath,
                        () => qualitySnapshot ??= CaptureQualityAsync(rootPath, cancellationToken),
                        cancellationToken));
                    continue;
                }
                if (CommitMessageWordRule.LooksLike(rule.RuleText))
                {
                    results.Add(ValidateCommitMessageConfiguration(rule));
                    continue;
                }
                if (!_rulesService.TryParse(rule.RuleText, out Rule parsedRule))
                {
                    results.Add(new ValidationResult(
                        rule.RuleText, rule.Enforcement, true,
                        "Unknown rule - skipped"));
                    continue;
                }

                var result = parsedRule switch
                {
                    Rule.LogAllFileChanges => ValidateLogAllFileChanges(files, rule),
                    Rule.LogFileChangesOver5Lines => await ValidateLogFileChangesOverLines(files, 5, rule, inputs, cancellationToken),
                    Rule.LogFileChangesOver10Lines => await ValidateLogFileChangesOverLines(files, 10, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityUnder20 => await ValidateCyclomaticComplexity(files, 20, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityUnder35 => await ValidateCyclomaticComplexity(files, 35, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityUnder60 => await ValidateCyclomaticComplexity(files, 60, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityDisabled => new ValidationResult(rule.RuleText, rule.Enforcement, true, "Disabled"),
                    Rule.RequireTestCoverageMinimum50 => ValidateTestCoverage(files, 50, rule),
                    Rule.RequireTestCoverageMinimum70 => ValidateTestCoverage(files, 70, rule),
                    Rule.RequireTestCoverageMinimum80 => ValidateTestCoverage(files, 80, rule),
                    Rule.RequireTestCoverageMinimum100 => ValidateTestCoverage(files, 100, rule),
                    Rule.SkipTestCoverage => new ValidationResult(rule.RuleText, rule.Enforcement, true, "Coverage check skipped"),
                    Rule.PackageChangeDetected => ValidatePackageChanges(files, rule),
                    Rule.RequireVibeRailsSessionLink => new ValidationResult(rule.RuleText, rule.Enforcement, true, SessionShareCommitRule.DeferredMessage),
                    Rule.FileLock or Rule.DirectoryLock => ValidatePathLock(
                        files,
                        rule,
                        Path.Combine(rootPath, "vc.rules.md"),
                        rootPath),
                    Rule.HumanVerified => new ValidationResult(rule.RuleText, rule.Enforcement, true, HumanSignatureRule.HumanVerifiedDeferredMessage),
                    Rule.SignedApproval => ValidateSignedApproval(
                        files,
                        rule,
                        Path.Combine(rootPath, "vc.rules.md"),
                        rootPath),
                    _ => new ValidationResult(rule.RuleText, rule.Enforcement, true, "Rule not implemented for pre-commit")
                };

                results.Add(result);
            }

            return new ValidationResultSet(results);
        }

        public async Task<ValidationResultSet> ValidateWithSourceAsync(
            List<string> files,
            List<RuleWithSource> rulesWithSource,
            string rootPath,
            CancellationToken cancellationToken)
        {
            var results = new List<ValidationResult>();
            Task<GitStagedSnapshot>? qualitySnapshot = null;
            var inputs = new ValidationInputs(rootPath, _agentFileService);

            foreach (var ruleWithSource in rulesWithSource)
            {
                var rule = ruleWithSource.Rule;
                var sourceFile = ruleWithSource.SourceFile;

                if (CodeQualityRule.LooksLike(rule.RuleText))
                {
                    results.Add(await ValidateCodeQualityAsync(rule, GetScopedFiles(files, sourceFile, rootPath), rootPath,
                        () => qualitySnapshot ??= CaptureQualityAsync(rootPath, cancellationToken),
                        cancellationToken));
                    continue;
                }

                if (CommitMessageWordRule.LooksLike(rule.RuleText))
                {
                    results.Add(ValidateCommitMessageConfiguration(rule));
                    continue;
                }

                if (!_rulesService.TryParse(rule.RuleText, out Rule parsedRule))
                {
                    results.Add(new ValidationResult(
                        rule.RuleText, rule.Enforcement, true,
                        "Unknown rule - skipped"));
                    continue;
                }

                // Scope files to the rule file's directory — a vc.rules.md file only governs
                // files in its own directory and subdirectories.
                var scopedFiles = GetScopedFiles(files, sourceFile, rootPath);

                var result = parsedRule switch
                {
                    Rule.LogAllFileChanges => await ValidateLogAllFileChangesWithSource(scopedFiles, rule, sourceFile, rootPath, inputs, cancellationToken),
                    Rule.LogFileChangesOver5Lines => await ValidateLogFileChangesOverLinesWithSource(scopedFiles, rootPath, 5, rule, sourceFile, inputs, cancellationToken),
                    Rule.LogFileChangesOver10Lines => await ValidateLogFileChangesOverLinesWithSource(scopedFiles, rootPath, 10, rule, sourceFile, inputs, cancellationToken),
                    Rule.CyclomaticComplexityUnder20 => await ValidateCyclomaticComplexity(scopedFiles, 20, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityUnder35 => await ValidateCyclomaticComplexity(scopedFiles, 35, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityUnder60 => await ValidateCyclomaticComplexity(scopedFiles, 60, rule, inputs, cancellationToken),
                    Rule.CyclomaticComplexityDisabled => new ValidationResult(rule.RuleText, rule.Enforcement, true, "Disabled"),
                    Rule.RequireTestCoverageMinimum50 => ValidateTestCoverage(scopedFiles, 50, rule),
                    Rule.RequireTestCoverageMinimum70 => ValidateTestCoverage(scopedFiles, 70, rule),
                    Rule.RequireTestCoverageMinimum80 => ValidateTestCoverage(scopedFiles, 80, rule),
                    Rule.RequireTestCoverageMinimum100 => ValidateTestCoverage(scopedFiles, 100, rule),
                    Rule.SkipTestCoverage => new ValidationResult(rule.RuleText, rule.Enforcement, true, "Coverage check skipped"),
                    Rule.PackageChangeDetected => ValidatePackageChanges(scopedFiles, rule),
                    Rule.RequireVibeRailsSessionLink => new ValidationResult(rule.RuleText, rule.Enforcement, true, SessionShareCommitRule.DeferredMessage),
                    Rule.FileLock or Rule.DirectoryLock => ValidatePathLock(
                        scopedFiles,
                        rule,
                        sourceFile,
                        rootPath),
                    Rule.HumanVerified => new ValidationResult(rule.RuleText, rule.Enforcement, true, HumanSignatureRule.HumanVerifiedDeferredMessage),
                    Rule.SignedApproval => ValidateSignedApproval(
                        scopedFiles,
                        rule,
                        sourceFile,
                        rootPath),
                    _ => new ValidationResult(rule.RuleText, rule.Enforcement, true, "Rule not implemented for pre-commit")
                };

                results.Add(result);
            }

            return new ValidationResultSet(results);
        }

        private async Task<GitStagedSnapshot> CaptureQualityAsync(string rootPath, CancellationToken cancellationToken)
        {
            var snapshot = await _snapshotProvider.CaptureWorkingTreeAsync(rootPath, cancellationToken);
            return snapshot with { QualityExemptions = _exemptions is null ? []
                : await _exemptions.GetRulesAsync(snapshot.RepositoryPath, cancellationToken) };
        }

        private static async Task<ValidationResult> ValidateCodeQualityAsync(
            RuleWithEnforcement rule, List<string> files, string rootPath,
            Func<Task<GitStagedSnapshot>> capture, CancellationToken cancellationToken)
        {
            if (!CodeQualityRule.TryParse(rule.RuleText, out var grade))
                return new(rule.RuleText, Enforcement.WARN, false,
                    "UNSUPPORTED: use Code quality minimum A, B or C. C is the lowest supported minimum.");

            if (files.Count == 0)
                return new(rule.RuleText, rule.Enforcement, true,
                    "Code quality skipped: no changed files in this rule's scope.");

            try
            {
                var snapshot = await capture();
                var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                var paths = files.Select(file => Path.GetFullPath(file, rootPath)).ToHashSet(comparison);
                var quality = CodeQualityRule.Evaluate(grade,
                    snapshot.Files.Where(file => paths.Contains(file.FullPath)
                        && !VibeRails.DB.CodeAnalyzerIgnoreRules.IsIgnored(file.RelativePath, snapshot.QualityExemptions ?? [])), cancellationToken);
                return new(rule.RuleText, rule.Enforcement, quality.IsValid, quality.Message);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
            {
                return new(rule.RuleText, rule.Enforcement, false,
                    $"UNSUPPORTED: Code quality could not be evaluated: {exception.Message}");
            }
        }

        private static ValidationResult ValidateCommitMessageConfiguration(RuleWithEnforcement rule) =>
            CommitMessageWordRule.TryParse(rule.RuleText, out _)
                ? new ValidationResult(rule.RuleText, rule.Enforcement, true,
                    "Deferred: checked against the final commit message by commit-msg.")
                : new ValidationResult(rule.RuleText, Enforcement.WARN, false,
                    $"UNSUPPORTED: invalid commit-message word list. {CommitMessageWordRule.SyntaxHelp}");

        private async Task<ValidationResult> ValidateLogAllFileChangesWithSource(
            List<string> files, RuleWithEnforcement rule, string sourceFile, string rootPath,
            ValidationInputs inputs, CancellationToken cancellationToken)
        {
            var normalizedDocumented = await inputs.DocumentedAsync(sourceFile, cancellationToken);

            // Find files that were changed but not documented
            var undocumentedFiles = files
                .Where(f => !RuleFileDocumentation.IsDeclaringFile(f, sourceFile, rootPath))
                .Where(f => !normalizedDocumented.Contains(NormalizePath(f, rootPath)))
                .ToList();

            if (undocumentedFiles.Count > 0)
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    false,
                    $"{undocumentedFiles.Count} changed file(s) not documented in vc.rules.md Files section",
                    undocumentedFiles);
            }

            return new ValidationResult(
                rule.RuleText,
                rule.Enforcement,
                true,
                "All changed files requiring documentation are documented",
                null);
        }

        private async Task<ValidationResult> ValidateLogFileChangesOverLinesWithSource(
            List<string> files, string rootPath, int threshold,
            RuleWithEnforcement rule, string sourceFile, ValidationInputs inputs, CancellationToken cancellationToken)
        {
            var normalizedDocumented = await inputs.DocumentedAsync(sourceFile, cancellationToken);

            var violations = new List<string>();

            foreach (var file in files)
            {
                if (RuleFileDocumentation.IsDeclaringFile(file, sourceFile, rootPath)) continue;

                var metrics = await inputs.ReadAsync(file, cancellationToken);
                if (metrics.Error is not null) return new(rule.RuleText, rule.Enforcement, false, metrics.Error, [file]);
                var lineCount = metrics.Lines;
                if (lineCount > threshold)
                {
                    // Check if this large file is documented
                    var normalizedFile = NormalizePath(file, rootPath);
                    if (!normalizedDocumented.Contains(normalizedFile))
                    {
                        violations.Add($"{file} ({lineCount} lines, not documented)");
                    }
                }
            }

            if (violations.Count > 0)
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    false,
                    $"{violations.Count} large file(s) (>{threshold} lines) not documented in vc.rules.md",
                    violations);
            }

            return new ValidationResult(rule.RuleText, rule.Enforcement, true,
                $"All large files (>{threshold} lines) are documented");
        }

        /// <summary>
        /// Returns only the changed files that fall within the rule file's directory (and subdirectories).
        /// A vc.rules.md file at "VibeRails/DB/vc.rules.md" only governs files under "VibeRails/DB/".
        /// A vc.rules.md file at the repo root governs all files.
        /// </summary>
        private static List<string> GetScopedFiles(List<string> files, string sourceFile, string rootPath)
        {
            var agentDir = Path.GetDirectoryName(Path.GetFullPath(sourceFile)) ?? "";
            var rootFull = Path.GetFullPath(rootPath);

            // Get the rule file directory's path relative to the repo root
            var relativeAgentDir = Path.GetRelativePath(rootFull, agentDir)
                .Replace('\\', '/');

            // If agent is at repo root, all files are in scope
            if (relativeAgentDir == ".")
                return files;

            // Ensure prefix ends with / for proper prefix matching
            var prefix = relativeAgentDir + "/";

            return files
                .Where(f => NormalizePath(f, rootPath)
                    .StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private static string NormalizePath(string path, string rootPath)
        {
            // Remove leading ./ or .\
            path = path.TrimStart('.').TrimStart('/', '\\');

            // Normalize separators
            path = path.Replace('\\', '/');

            return path;
        }

        /// <summary>
        /// Working-tree preview of a signed approval. A signature can only be checked against the final
        /// commit message, so a changed path reports the deferred requirement rather than a violation;
        /// an unchanged path passes. Unparsable text is inert here for the same reason as a broken lock.
        /// </summary>
        private static ValidationResult ValidateSignedApproval(
            List<string> files,
            RuleWithEnforcement rule,
            string sourceFile,
            string rootPath)
        {
            if (!HumanSignatureRule.TryParseSignedApproval(rule.RuleText, out var approval))
                return new ValidationResult(rule.RuleText, rule.Enforcement, true,
                    $"Signed approval ignored - invalid syntax. {HumanSignatureRule.SignedApprovalSyntaxHelp}");

            var specification = new PathLockSpecification(PathLockKind.Directory, approval.RelativePath);
            if (!PathLockRule.TryResolveRepositoryPath(specification, sourceFile, rootPath,
                    out var approvalPath, out var error, "approval path"))
                return new ValidationResult(rule.RuleText, rule.Enforcement, true, $"Signed approval ignored - {error}");

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var changed = files.Any(file => PathLockRule.Matches(specification, approvalPath, file,
                previousRepositoryPath: null, sourceAgentRepositoryPath: string.Empty, comparison));
            return new ValidationResult(rule.RuleText, rule.Enforcement, true, changed
                ? HumanSignatureRule.SignedApprovalDeferredMessage(approvalPath, approval.Approvers)
                : $"'{approvalPath}' was not changed");
        }

        private static ValidationResult ValidatePathLock(
            List<string> files,
            RuleWithEnforcement rule,
            string sourceFile,
            string rootPath)
        {
            // A lock that cannot be parsed or resolved is inert, not violated. It has no path to
            // compare against, so failing it would report on every file of every commit — and at
            // STOP enforcement that blocks all work until the vc.rules.md is hand-edited, possibly
            // the very file the lock covers. The message still names the problem so a hand-edited
            // typo is visible in the hook output instead of silently disabling the lock.
            if (!PathLockRule.TryParse(rule.RuleText, out var pathLock))
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    true,
                    "Path lock ignored - invalid syntax. Use File Lock('path/to/file') or Directory Lock('path/to/directory').");
            }

            if (!PathLockRule.TryResolveRepositoryPath(
                    pathLock,
                    sourceFile,
                    rootPath,
                    out var lockedPath,
                    out var error))
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    true,
                    $"Path lock ignored - {error}");
            }

            var sourcePath = Path.GetRelativePath(rootPath, sourceFile).Replace('\\', '/');
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var affectedFiles = files
                .Where(file => PathLockRule.Matches(
                    pathLock,
                    lockedPath,
                    file,
                    previousRepositoryPath: null,
                    sourcePath,
                    comparison))
                .ToList();

            if (affectedFiles.Count == 0)
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    true,
                    $"Locked path '{lockedPath}' was not changed");
            }

            return new ValidationResult(
                rule.RuleText,
                rule.Enforcement,
                false,
                $"Locked path '{lockedPath}' has {affectedFiles.Count} change(s)",
                affectedFiles);
        }

        private ValidationResult ValidateLogAllFileChanges(
            List<string> files, RuleWithEnforcement rule)
        {
            // Legacy method without source - just reports file count
            return new ValidationResult(
                rule.RuleText,
                rule.Enforcement,
                true,
                $"{files.Count} file(s) changed (use ValidateWithSourceAsync for full validation)",
                files);
        }

        private async Task<ValidationResult> ValidateLogFileChangesOverLines(
            List<string> files, int threshold,
            RuleWithEnforcement rule, ValidationInputs inputs, CancellationToken cancellationToken)
        {
            var largeChanges = new List<string>();

            foreach (var file in files)
            {
                var metrics = await inputs.ReadAsync(file, cancellationToken);
                if (metrics.Error is not null) return new(rule.RuleText, rule.Enforcement, false, metrics.Error, [file]);
                var lineCount = metrics.Lines;
                if (lineCount > threshold)
                {
                    largeChanges.Add($"{file} ({lineCount} lines)");
                }
            }

            if (largeChanges.Count > 0)
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    false,
                    $"{largeChanges.Count} file(s) exceed {threshold} line threshold",
                    largeChanges);
            }

            return new ValidationResult(rule.RuleText, rule.Enforcement, true);
        }

        // One validation run owns the cache. Retain counts, never the changed file bodies.
        private sealed record FileMetrics(int Lines = 0, int Complexity = 0, string? Error = null);

        private sealed class ValidationInputs(string root, IAgentFileService agents)
        {
            private readonly GitStagedSnapshotProvider.WorkingTreePathGuard guard = new(root);
            private readonly Dictionary<string, HashSet<string>> documented = new(StringComparer.Ordinal);
            private readonly Dictionary<string, FileMetrics> metrics = new(StringComparer.Ordinal);

            public async Task<HashSet<string>> DocumentedAsync(string source, CancellationToken ct)
            {
                if (documented.TryGetValue(source, out var known)) return known;
                var files = await agents.GetDocumentedFilesAsync(source, ct);
                return documented[source] = files.Select(f => NormalizePath(f, root)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            public async Task<FileMetrics> ReadAsync(string file, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                if (metrics.TryGetValue(file, out var known)) return known;
                var path = Path.GetFullPath(file, root);
                if (!File.Exists(path)) return new(); // deleted
                var info = guard.RegularFile(path);
                if (info is null) return new(Error: $"Cannot validate {file}: not a regular file inside the repository.");
                try
                {
                    string text = await ValidationText.ReadAsync(path, ct);
                    int lines = 0;
                    for (int i = 0; i < text.Length; i++)
                        if (text[i] == '\n' || text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')) lines++;
                    if (text.Length > 0 && text[^1] is not ('\n' or '\r')) lines++;
                    return metrics[file] = new(lines, EstimateComplexity(text));
                }
                catch (InvalidDataException ex)
                {
                    return new(Error: $"Cannot validate {file}: {ex.Message}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new(Error: $"Cannot read {file} for validation.");
                }
            }
        }

        private async Task<ValidationResult> ValidateCyclomaticComplexity(
            List<string> files, int threshold,
            RuleWithEnforcement rule, ValidationInputs inputs, CancellationToken cancellationToken)
        {
            var violations = new List<string>();

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".cs" && ext != ".js" && ext != ".ts") continue;

                var metrics = await inputs.ReadAsync(file, cancellationToken);
                if (metrics.Error is not null) return new(rule.RuleText, rule.Enforcement, false, metrics.Error, [file]);
                var complexity = metrics.Complexity;
                if (complexity >= threshold)
                {
                    violations.Add($"{file} (estimated complexity: {complexity})");
                }
            }

            if (violations.Count > 0)
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    false,
                    $"{violations.Count} file(s) are not under the complexity limit of {threshold}",
                    violations);
            }

            return new ValidationResult(rule.RuleText, rule.Enforcement, true);
        }

        private static int EstimateComplexity(string content)
        {
            var decisionKeywords = new[] { " if ", " if(", " else ", " switch ", " case ", " for ", " for(", " foreach ", " foreach(", " while ", " while(", " do ", " catch ", "&&", "||", "?" };

            int complexity = 1;
            foreach (var keyword in decisionKeywords)
            {
                complexity += CountOccurrences(content, keyword);
            }

            return complexity;
        }

        private static int CountOccurrences(string content, string keyword)
        {
            int count = 0;
            int index = 0;
            while ((index = content.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase)) != -1)
            {
                count++;
                index += keyword.Length;
            }
            return count;
        }

        private ValidationResult ValidateTestCoverage(
            List<string> files, int minimumPercent, RuleWithEnforcement rule)
        {
            var codeFiles = files.Where(f => IsCodeFile(f) && !IsTestFile(f)).ToList();
            var testFiles = files.Where(f => IsTestFile(f)).ToList();

            var missingTests = new List<string>();

            foreach (var codeFile in codeFiles)
            {
                var baseName = Path.GetFileNameWithoutExtension(codeFile);
                var hasTest = files.Any(f =>
                    f.Contains($"{baseName}Tests", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains($"{baseName}Test", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains($"{baseName}.test", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains($"{baseName}.spec", StringComparison.OrdinalIgnoreCase));

                if (!hasTest)
                {
                    missingTests.Add(codeFile);
                }
            }

            var passed = missingTests.Count == 0;
            return new ValidationResult(
                rule.RuleText,
                rule.Enforcement,
                passed,
                passed
                    ? $"Test coverage check: {codeFiles.Count} code files, {testFiles.Count} test files in commit"
                    : $"Test coverage minimum {minimumPercent}% not satisfied: {missingTests.Count} code file(s) have no matching test in this commit",
                missingTests.Count > 0 ? missingTests : null);
        }

        private bool IsCodeFile(string file)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            return ext is ".cs" or ".js" or ".ts" or ".py" or ".java";
        }

        // One classifier for the Rules page, the Git hook (RulesTool) and the legacy validators,
        // so "is this production code" cannot be answered differently by different callers.
        private static readonly FileClassifier TestFileClassifier = new();

        private bool IsTestFile(string file) => TestFileClassifier.IsTestFile(file);

        private static readonly HashSet<string> PackageFileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            // Node.js / JavaScript
            "package.json",
            "package-lock.json",
            "yarn.lock",
            "pnpm-lock.yaml",
            // Python
            "requirements.txt",
            "Pipfile",
            "Pipfile.lock",
            "pyproject.toml",
            "poetry.lock",
            "setup.py",
            // .NET
            "packages.config",
            "Directory.Packages.props",
            // Java / Kotlin
            "pom.xml",
            "build.gradle",
            "build.gradle.kts",
            "settings.gradle",
            "settings.gradle.kts",
            // Ruby
            "Gemfile",
            "Gemfile.lock",
            // Rust
            "Cargo.toml",
            "Cargo.lock",
            // Go
            "go.mod",
            "go.sum",
            // PHP
            "composer.json",
            "composer.lock"
        };

        private static readonly HashSet<string> PackageFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".csproj",
            ".fsproj",
            ".vbproj"
        };

        private ValidationResult ValidatePackageChanges(List<string> files, RuleWithEnforcement rule)
        {
            var packageFiles = files.Where(IsPackageFile).ToList();

            if (packageFiles.Count == 0)
            {
                return new ValidationResult(
                    rule.RuleText,
                    rule.Enforcement,
                    true,
                    "No package files changed");
            }

            return new ValidationResult(
                rule.RuleText,
                rule.Enforcement,
                false,
                $"{packageFiles.Count} package file(s) changed",
                packageFiles);
        }

        private bool IsPackageFile(string file)
        {
            var fileName = Path.GetFileName(file);
            if (PackageFileNames.Contains(fileName))
                return true;

            var ext = Path.GetExtension(file);
            if (PackageFileExtensions.Contains(ext))
                return true;

            return false;
        }
    }
}
