using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol.Server;
using Serilog;
using VibeRails.Services;
using VibeRails.Services.Git;
using VibeRails.Services.GitPreflight;
using VibeRails.Services.Board;
using VibeRails.Services.VCA;
using VibeRails.Services.VCA.Hooks;

namespace VibeRails.Services.Mcp.Tools;

/// <summary>
/// VCA rule-validation MCP tool. Exposed over the in-process HTTP transport at /mcp.
/// MCP normalizes the method name to snake_case (<c>validate_vca</c>).
/// </summary>
[McpServerToolType]
public class RulesTool(IGitStagedSnapshotProvider snapshotProvider, CodeQualityExemptionService? exemptions = null,
    StopBypassService? stopBypasses = null)
{
    private static readonly IFileClassifier FileClassifier = new FileClassifier();
    private static readonly StringComparer GitPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly StringComparison GitPathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private sealed record StagedFileSnapshot(
        string RelativePath,
        string FullPath,
        int? ChangedLineCount,
        bool ExistsInIndex,
        GitStagedChangeKind ChangeKind,
        string? PreviousRelativePath = null,
        string? Content = null,
        // The committed (HEAD) text. Only the staged-snapshot path fills it, and only signature
        // rules read it: see AddCommittedSignatureRules.
        string? PreviousContent = null);

    private sealed record AgentFileSnapshot(
        string RelativePath,
        string FullPath,
        string Content)
    {
        private HashSet<string>? documented;
        public HashSet<string> DocumentedFiles(string gitRoot) => documented ??= ParseDocumentedFiles(this, gitRoot);
        public AgentRuleDocument Document { get; } = AgentRuleSectionReader.ParseDocument(Content);
    }

    private sealed record VcaRuleSnapshot(
        string RuleText,
        string Enforcement,
        AgentFileSnapshot Source,
        // A signature rule the committed vc.rules.md declares and this commit removes or weakens.
        bool RemovedFromPolicy = false);

    /// <summary>
    /// A signature rule this commit adds, or raises, that is not in force until the commit lands.
    /// <paramref name="CommittedEnforcement"/> is the level HEAD declares, or null for a new rule.
    /// </summary>
    private sealed record PendingSignatureRule(VcaRuleSnapshot Rule, string? CommittedEnforcement);

    private enum RuleValidationState
    {
        Passed,
        Violated,
        Deferred,

        // No validator matched the rule text at all. Distinct from Violated because it says
        // nothing about the staged code — it says the rule is unenforceable as written. Blocking
        // a commit over it punishes the wrong thing at the wrong moment, so it is always reported
        // as a warning no matter what enforcement level the line declared.
        Unrecognized
    }

    private sealed record RuleValidationResult(
        RuleValidationState State,
        string Message,
        // Set when a person can resolve the violation by signing in the Git Guard popup.
        HumanSignatureRequest? SignatureRequest = null,
        // The exact fix, when the validator knows it (the Files lines to add). Leads the guidance.
        string? FixHint = null)
    {
        public static RuleValidationResult Pass(string message) =>
            new(RuleValidationState.Passed, message);

        public static RuleValidationResult Violation(string message, string? fixHint = null) =>
            new(RuleValidationState.Violated, message, FixHint: fixHint);

        public static RuleValidationResult SignatureNeeded(string message, HumanSignatureRequest request) =>
            new(RuleValidationState.Violated, message, request);

        public static RuleValidationResult Deferred(string message) =>
            new(RuleValidationState.Deferred, message);

        public static RuleValidationResult Unrecognized(string message) =>
            new(RuleValidationState.Unrecognized, message);
    }

    [McpServerTool]
    [Description("Validates staged files against VCA rules defined in vc.rules.md files. Supports '- [WARN] Rule' and '- Rule (WARN)' formats. Call this BEFORE attempting to commit changes. COMMIT-level violations require acknowledgment. For intentional changes blocked by STOP, request human approval using request_stop_bypass with a reason and intended commit message. Check get_stop_bypass_status; retry the commit only after approval, without changing the staged snapshot. Never substitute --no-verify. If these tools are missing, report the runtime/version mismatch.")]
    public async Task<string> ValidateVca()
    {
        var report = await ValidateVcaReportAsync(snapshotProvider, Directory.GetCurrentDirectory(), exemptions: exemptions);
        return report.Output;
    }

    [McpServerTool]
    [Description("Requests human approval to bypass the current staged snapshot's STOP violations. Supply WHY and the intended commit message to include message rules. Opens a separate signing popup; never ask for a private key or password through MCP. Returns pending, not approved. Poll get_stop_bypass_status; after approval retry the commit without restaging. The hook records the signed reason in the commit.")]
    public async Task<string> RequestStopBypass(string reason, string? commitMessage = null, CancellationToken cancellationToken = default)
    {
        try { return await (stopBypasses ?? new StopBypassService(snapshotProvider)).RequestAsync(
            Directory.GetCurrentDirectory(), reason, commitMessage, cancellationToken); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        { return "STOP bypass not requested: " + ex.Message; }
    }

    [McpServerTool]
    [Description("Checks the current worktree's signed STOP-bypass request. Pending never means approved. No keys or passwords are returned; changed staged content requires a new request.")]
    public async Task<string> GetStopBypassStatus(CancellationToken cancellationToken = default)
    {
        try { return await (stopBypasses ?? new StopBypassService(snapshotProvider)).StatusAsync(Directory.GetCurrentDirectory(), cancellationToken); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return "STOP bypass status unavailable: " + ex.Message; }
    }

    internal static async Task<VcaToolValidationReport> ValidateVcaReportAsync(
        IGitStagedSnapshotProvider snapshotProvider,
        string? workingDirectory = null,
        string? commitMessage = null,
        bool validateCommitMessage = false,
        CancellationToken cancellationToken = default,
        GitStagedSnapshot? stagedSnapshot = null,
        bool workingTreeScope = false,
        ICommitSignatureVerifier? signatureVerifier = null, CodeQualityExemptionService? exemptions = null,
        VerifiedStopBypass? stopBypass = null)
    {
        // "changed" when validating a working-tree snapshot, "staged" when validating the
        // index — the transcript must name what was actually looked at.
        var scopeNoun = workingTreeScope ? "changed" : "staged";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var workDir = stagedSnapshot?.RepositoryPath
                ?? workingDirectory
                ?? Directory.GetCurrentDirectory();

            // Find git root
            var gitRoot = stagedSnapshot?.RepositoryPath ?? FindGitRoot(workDir);
            if (gitRoot == null)
            {
                return VcaToolValidationReport.Pass("SKIP: Not in a git repository.");
            }

            // Get staged files
            var indexPaths = stagedSnapshot == null
                ? await GetIndexPathsAsync(gitRoot, cancellationToken)
                : stagedSnapshot.AgentFiles.Select(file => file.RelativePath).ToHashSet(GitPathComparer);
            var stagedFiles = stagedSnapshot == null
                ? await GetStagedFilesAsync(gitRoot, indexPaths, cancellationToken)
                : stagedSnapshot.Files.Select(file => new StagedFileSnapshot(
                    file.RelativePath,
                    file.FullPath,
                    file.ChangedLineCount,
                    file.ExistsInIndex,
                    file.ChangeKind,
                    file.PreviousRelativePath,
                    file.Content,
                    file.PreviousContent)).ToList();
            if (stagedFiles.Count == 0 && !validateCommitMessage)
            {
                return VcaToolValidationReport.Pass(
                    $"PASS: No {scopeNoun} files to validate.",
                    stagedFileCount: 0);
            }

            // Signature rules are decided by the committed text of a changed vc.rules.md, which only
            // the snapshot carries. The direct MCP reader takes it before reading any policy.
            if (stagedSnapshot is null && stagedFiles.Any(file => IsAgentFilePath(file.RelativePath)
                    || (file.PreviousRelativePath is { } previous && IsAgentFilePath(previous))))
            {
                var policySnapshot = await snapshotProvider.CaptureAsync(gitRoot, cancellationToken);
                return await ValidateVcaReportAsync(snapshotProvider, gitRoot, commitMessage, validateCommitMessage,
                    cancellationToken, policySnapshot, workingTreeScope, signatureVerifier, exemptions);
            }

            // Find vc.rules.md files
            var agentFiles = stagedSnapshot == null
                ? await GetAgentFilesFromIndexAsync(gitRoot, indexPaths, cancellationToken)
                : stagedSnapshot.AgentFiles.Select(file => new AgentFileSnapshot(
                    file.RelativePath,
                    ToFullPath(gitRoot, file.RelativePath),
                    file.Content)).ToList();
            // Parse rules from vc.rules.md files
            var allRules = new List<VcaRuleSnapshot>();
            foreach (var agentFile in agentFiles)
            {
                allRules.AddRange(ParseRules(agentFile.Document, agentFile.FullPath)
                    .Select(rule => new VcaRuleSnapshot(rule.RuleText, rule.Enforcement, agentFile)));
            }

            // Before the "no rule files" answer: a commit that deletes the last vc.rules.md, or stages
            // it as something unreadable, still owes the signatures that file demanded.
            var pendingSignatureRules = DeferNewSignatureRules(allRules, stagedFiles, gitRoot);
            AddCommittedSignatureRules(allRules, stagedFiles, gitRoot);

            if (agentFiles.Count == 0 && allRules.Count == 0)
            {
                return VcaToolValidationReport.Pass(
                    "PASS: No vc.rules.md files found. No VCA rules to check.",
                    stagedFiles.Count);
            }

            if (allRules.Count == 0 && pendingSignatureRules.Count == 0)
            {
                return VcaToolValidationReport.Pass(
                    "PASS: No VCA rules defined in vc.rules.md files.",
                    stagedFiles.Count);
            }

            // Quality must score the same immutable added-code snapshot as Git Guard,
            // including on the direct MCP path. Re-read policy from that snapshot too.
            if (stagedSnapshot is null && allRules.Any(rule =>
                rule.Enforcement is not ("SKIP" or "DISABLED")
                && CodeQualityRule.TryParse(rule.RuleText, out _)
                && GetScopedFiles(stagedFiles, rule.Source.FullPath, gitRoot).Count > 0))
            {
                var qualitySnapshot = await snapshotProvider.CaptureAsync(gitRoot, cancellationToken);
                return await ValidateVcaReportAsync(snapshotProvider, gitRoot, commitMessage, validateCommitMessage,
                    cancellationToken, qualitySnapshot, workingTreeScope, signatureVerifier, exemptions);
            }

            if (stagedSnapshot is { QualityExemptions: null } && exemptions is not null
                && allRules.Any(rule => rule.Enforcement is not ("SKIP" or "DISABLED") && CodeQualityRule.TryParse(rule.RuleText, out _)))
                stagedSnapshot = stagedSnapshot with { QualityExemptions = await exemptions.GetRulesAsync(gitRoot, cancellationToken) };

            // Validate against rules
            var violations = new List<string>();
            var warnings = new List<string>();
            var deferredChecks = new List<string>();
            var qualityChecks = new List<string>();
            var commitViolations = new List<(string RuleText, string SourceFile, string Slug)>();
            var requiredAcknowledgments = new List<string>();
            var findings = new List<VcaRuleFinding>();
            var ruleViolations = new List<VcaRuleViolation>();
            var hasStopViolation = false;
            var evaluatedRuleCount = 0;

            foreach (var rule in allRules)
            {
                var ruleText = rule.RuleText;
                var enforcement = rule.Enforcement;
                var sourceFile = rule.Source.FullPath;

                if (enforcement == "SKIP" || enforcement == "DISABLED")
                {
                    continue;
                }

                var scopedFiles = GetScopedFiles(stagedFiles, sourceFile, gitRoot);
                var isCommitMessageRule = IsCommitMessageRule(ruleText);
                if (scopedFiles.Count == 0
                    && !(validateCommitMessage && stagedFiles.Count == 0 && isCommitMessageRule))
                {
                    continue;
                }

                evaluatedRuleCount++;
                // Pass sourceFile for rules that need to check against Files section
                var validation = await ValidateRuleAsync(
                    ruleText,
                    scopedFiles,
                    gitRoot,
                    rule.Source,
                    commitMessage,
                    validateCommitMessage,
                    cancellationToken,
                    stagedSnapshot,
                    signatureVerifier,
                    rule.RemovedFromPolicy);

                if (validation.State == RuleValidationState.Passed && CodeQualityRule.LooksLike(ruleText))
                    qualityChecks.Add($"{ruleText}: {validation.Message}");

                if (validation.State == RuleValidationState.Deferred)
                {
                    deferredChecks.Add($"[DEFERRED] {ruleText}: {validation.Message}");
                    var sourcePath = GetRuleSourcePath(sourceFile, gitRoot);
                    findings.Add(new VcaRuleFinding(
                        VcaRuleFindingKind.Deferred,
                        enforcement,
                        ruleText,
                        validation.Message,
                        sourcePath,
                        BuildFindingGuidance(
                            VcaRuleFindingKind.Deferred,
                            validation.Message,
                            sourcePath)));
                    continue;
                }

                // A rule no validator understands is a problem with the rule, not with the commit.
                // It is reported so it cannot rot unnoticed, and reported as a warning so a typo
                // in vc.rules.md can never stand between the user and a commit — the enforcement
                // level on the line describes a check that is not actually running.
                if (validation.State == RuleValidationState.Unrecognized)
                {
                    var unrecognizedPath = GetRuleSourcePath(sourceFile, gitRoot);
                    warnings.Add($"[WARN] {ruleText}: {validation.Message}");
                    findings.Add(new VcaRuleFinding(
                        VcaRuleFindingKind.Warning,
                        enforcement,
                        ruleText,
                        validation.Message,
                        unrecognizedPath,
                        $"Git Guard cannot evaluate this rule as written. Update or remove it in "
                            + $"{unrecognizedPath}. Until then it enforces nothing, whatever level it declares."));
                    continue;
                }

                if (validation.State == RuleValidationState.Violated)
                {
                    var message = validation.Message;
                    var sourceId = GetRuleSourceId(sourceFile, gitRoot);
                    var sourcePath = GetRuleSourcePath(sourceFile, gitRoot);
                    var location = DescribeRuleLocation(rule, sourcePath);
                    var slug = GenerateRuleSlug(ruleText);
                    ruleViolations.Add(new(ruleText, sourcePath, enforcement, message,
                        scopedFiles.SelectMany(file => file.PreviousRelativePath is { } previous
                            ? new[] { file.RelativePath, previous } : new[] { file.RelativePath })
                            .Distinct(StringComparer.Ordinal).ToArray()));

                    if (enforcement == "STOP" && stopBypass?.Covers(sourcePath, ruleText, validation.SignatureRequest?.Approvers) == true)
                    {
                        var explanation = $"Signed STOP bypass by {stopBypass.SignerEmail}. Reason: {stopBypass.Scope.Reason}";
                        warnings.Add($"[STOP BYPASSED] {ruleText}: {explanation}");
                        findings.Add(new(VcaRuleFindingKind.Warning, enforcement, ruleText, explanation, sourcePath,
                            "The signed exception and reason must remain in the commit message."));
                        continue;
                    }

                    if (enforcement == "WARN")
                    {
                        warnings.Add($"[WARN] {ruleText}: {message}");
                        findings.Add(new VcaRuleFinding(
                            VcaRuleFindingKind.Warning,
                            enforcement,
                            ruleText,
                            message,
                            sourcePath,
                            BuildFindingGuidance(
                                VcaRuleFindingKind.Warning,
                                message,
                                sourcePath,
                                location,
                                validation.FixHint),
                            SignatureRequest: validation.SignatureRequest));
                    }
                    else if (enforcement == "COMMIT")
                    {
                        commitViolations.Add((ruleText, sourceFile, slug));
                        var token = $"[VCA:{sourceId}:{slug}]";
                        requiredAcknowledgments.Add(token);
                        violations.Add($"[COMMIT] {ruleText}: {message}\n  Acknowledgment needed: {token} Reason: <your explanation>"
                            + (validation.FixHint is { } commitFix ? $"\n  Or fix it: {commitFix}" : ""));
                        findings.Add(new VcaRuleFinding(
                            VcaRuleFindingKind.AcknowledgmentRequired,
                            enforcement,
                            ruleText,
                            message,
                            sourcePath,
                            BuildFindingGuidance(
                                VcaRuleFindingKind.AcknowledgmentRequired,
                                message,
                                sourcePath,
                                location,
                                validation.FixHint),
                            token,
                            validation.SignatureRequest));
                    }
                    else if (enforcement == "STOP")
                    {
                        hasStopViolation = true;
                        var guidance = BuildFindingGuidance(
                            VcaRuleFindingKind.Blocked,
                            message,
                            sourcePath,
                            location,
                            validation.FixHint);
                        violations.Add($"[STOP] {ruleText}: {message}\n  {guidance}");
                        findings.Add(new VcaRuleFinding(
                            VcaRuleFindingKind.Blocked,
                            enforcement,
                            ruleText,
                            message,
                            sourcePath,
                            guidance,
                            SignatureRequest: validation.SignatureRequest));
                    }
                }
            }

            // Reported, never enforced: a warning is the one finding that says "not checked on this commit"
            // without blocking it.
            foreach (var pending in pendingSignatureRules.Where(pending => pending.Rule.Enforcement is not ("SKIP" or "DISABLED")))
            {
                var rule = pending.Rule;
                var sourcePath = GetRuleSourcePath(rule.Source.FullPath, gitRoot);
                var message = pending.CommittedEnforcement is null
                    ? "New in this commit, so it is not enforced on it. Git Guard enforces it from the next commit."
                    : $"This commit raises it from {pending.CommittedEnforcement} to {rule.Enforcement}. This commit is checked at "
                        + $"{pending.CommittedEnforcement}; {rule.Enforcement} applies from the next commit.";
                warnings.Add($"[WARN] {rule.RuleText}: {message}");
                findings.Add(new VcaRuleFinding(
                    VcaRuleFindingKind.Warning,
                    rule.Enforcement,
                    rule.RuleText,
                    message,
                    sourcePath,
                    "Signature rules govern the commits after the one that adds them. Removing or weakening a "
                        + "committed one needs the signature it asks for."));
            }

            // Build response
            var result = new System.Text.StringBuilder();
            result.AppendLine($"Validated {stagedFiles.Count} {scopeNoun} file(s) against {evaluatedRuleCount} applicable rule(s).");
            result.AppendLine();
            foreach (var qualityCheck in qualityChecks)
                result.AppendLine(qualityCheck);

            if (violations.Count == 0 && warnings.Count == 0 && deferredChecks.Count == 0)
            {
                result.AppendLine("PASS: All VCA rules satisfied.");
                return new VcaToolValidationReport(
                    result.ToString(),
                    HasError: false,
                    HasStopViolation: false,
                    RequiredAcknowledgments: [],
                    StagedFileCount: stagedFiles.Count,
                    ApplicableRuleCount: evaluatedRuleCount,
                    Findings: []);
            }

            if (warnings.Count > 0)
            {
                result.AppendLine("WARNINGS (these won't block commit):");
                foreach (var warning in warnings)
                {
                    result.AppendLine($"  {warning}");
                }
                result.AppendLine();
            }

            if (deferredChecks.Count > 0)
            {
                result.AppendLine("DEFERRED CHECKS (evaluated by a later Git hook):");
                foreach (var deferredCheck in deferredChecks)
                {
                    result.AppendLine($"  {deferredCheck}");
                }
                result.AppendLine();
            }

            if (violations.Count > 0)
            {
                if (hasStopViolation)
                {
                    result.AppendLine("FAIL: STOP-level violations detected. Cannot commit.");
                }
                else
                {
                    result.AppendLine("COMMIT-LEVEL VIOLATIONS (require acknowledgment in commit message):");
                }

                foreach (var violation in violations)
                {
                    result.AppendLine($"  {violation}");
                }

                if (commitViolations.Count > 0 && !hasStopViolation)
                {
                    result.AppendLine();
                    result.AppendLine("To commit, include acknowledgments like:");
                    foreach (var (ruleText, sourceFile, slug) in commitViolations.Take(3))
                    {
                        var sourceId = GetRuleSourceId(sourceFile, gitRoot);
                        result.AppendLine($"  [VCA:{sourceId}:{slug}] Reason: <explain why this is acceptable>");
                    }
                }
            }
            else
            {
                result.AppendLine("PASS: No blocking VCA violations detected.");
            }

            return new VcaToolValidationReport(
                result.ToString(),
                HasError: false,
                HasStopViolation: hasStopViolation,
                RequiredAcknowledgments: requiredAcknowledgments.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                StagedFileCount: stagedFiles.Count,
                ApplicableRuleCount: evaluatedRuleCount,
                Findings: findings,
                Violations: ruleViolations);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to validate VCA rules for working directory {WorkDir}", workingDirectory ?? "current");
            return new VcaToolValidationReport(
                $"ERROR: Failed to validate VCA rules: {ex.Message}",
                HasError: true,
                HasStopViolation: false,
                RequiredAcknowledgments: [],
                StagedFileCount: 0,
                ApplicableRuleCount: 0,
                Findings: []);
        }
    }

    /// <summary>
    /// Rules declared by one vc.rules.md, deduplicated. Discovery itself lives in
    /// <see cref="AgentRuleSectionReader"/> so the Rules page and this hook cannot disagree about
    /// what a file declares — they did, and the hook ended up enforcing fenced documentation
    /// examples that the page could not show.
    /// </summary>
    internal static List<(string RuleText, string Enforcement, string SourceFile)> ParseRules(
        string content,
        string sourceFile) => ParseRules(AgentRuleSectionReader.ParseDocument(content), sourceFile);

    private static List<(string RuleText, string Enforcement, string SourceFile)> ParseRules(
        AgentRuleDocument document, string sourceFile)
    {
        var rules = new List<(string RuleText, string Enforcement, string SourceFile)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in document.Rules.Select(item => item.Rule))
        {
            AddRuleIfNew(rules, seen, rule.RuleText, rule.Enforcement, sourceFile);
        }

        return rules;
    }

    private static void AddRuleIfNew(
        List<(string RuleText, string Enforcement, string SourceFile)> rules,
        HashSet<string> seen,
        string ruleText,
        string enforcement,
        string sourceFile)
    {
        if (string.IsNullOrWhiteSpace(ruleText))
        {
            return;
        }

        var key = $"{sourceFile}\n{enforcement}\n{ruleText}";
        if (seen.Add(key))
        {
            rules.Add((ruleText, enforcement, sourceFile));
        }
    }

    private static string? FindGitRoot(string startPath)
    {
        var current = startPath;
        while (!string.IsNullOrEmpty(current))
        {
            // In a linked worktree or submodule, `.git` is a FILE (a gitdir pointer), not a
            // directory — checking only Directory.Exists would walk past the real root and
            // wrongly report "not a git repository", silently skipping all VCA validation.
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit))
            {
                return current;
            }
            var parent = Directory.GetParent(current);
            if (parent == null) break;
            current = parent.FullName;
        }
        return null;
    }

    private static async Task<HashSet<string>> GetIndexPathsAsync(
        string gitRoot,
        CancellationToken cancellationToken)
    {
        var result = await GitCli.RunAsync(
            gitRoot,
            ["--no-pager", "ls-files", "--cached", "-z"],
            cancellationToken);
        EnsureGitSucceeded(result, "git ls-files --cached", gitRoot);

        return SplitNullDelimited(result.StdOut)
            .Select(NormalizeGitPath)
            .ToHashSet(GitPathComparer);
    }

    private static async Task<List<StagedFileSnapshot>> GetStagedFilesAsync(
        string gitRoot,
        IReadOnlySet<string> indexPaths,
        CancellationToken cancellationToken)
    {
        // `-z` is essential: newline, tab, quote, and backslash are all legal in Git paths.
        // `--no-renames` also keeps numstat records to one unambiguous path apiece.
        var namesResult = await GitCli.RunAsync(
            gitRoot,
            ["--no-pager", "diff", "--cached", "--name-only", "--no-renames", "-z"],
            cancellationToken);
        EnsureGitSucceeded(namesResult, "git diff --cached --name-only", gitRoot);

        var lineCounts = await GetStagedChangedLineCountsAsync(gitRoot, cancellationToken);
        return SplitNullDelimited(namesResult.StdOut)
            .Select(NormalizeGitPath)
            .Where(path => path.Length > 0)
            .Distinct(GitPathComparer)
            .Select(path => new StagedFileSnapshot(
                path,
                ToFullPath(gitRoot, path),
                lineCounts.GetValueOrDefault(path),
                indexPaths.Contains(path),
                indexPaths.Contains(path) ? GitStagedChangeKind.Unknown : GitStagedChangeKind.Deleted))
            .ToList();
    }

    private static async Task<Dictionary<string, int?>> GetStagedChangedLineCountsAsync(
        string gitRoot,
        CancellationToken cancellationToken)
    {
        var result = await GitCli.RunAsync(
            gitRoot,
            ["--no-pager", "diff", "--cached", "--numstat", "--no-renames", "-z"],
            cancellationToken);
        EnsureGitSucceeded(result, "git diff --cached --numstat", gitRoot);

        var counts = new Dictionary<string, int?>(GitPathComparer);
        foreach (var record in SplitNullDelimited(result.StdOut))
        {
            var firstTab = record.IndexOf('\t');
            var secondTab = firstTab < 0 ? -1 : record.IndexOf('\t', firstTab + 1);
            if (firstTab < 0 || secondTab < 0)
            {
                throw new InvalidOperationException("git diff --cached --numstat returned a malformed record.");
            }

            var addedText = record[..firstTab];
            var deletedText = record[(firstTab + 1)..secondTab];
            var path = NormalizeGitPath(record[(secondTab + 1)..]);
            if (path.Length == 0)
            {
                continue;
            }

            counts[path] = int.TryParse(addedText, out var added)
                && int.TryParse(deletedText, out var deleted)
                    ? checked(added + deleted)
                    : null;
        }

        return counts;
    }

    private static async Task<List<AgentFileSnapshot>> GetAgentFilesFromIndexAsync(
        string gitRoot,
        IEnumerable<string> indexPaths,
        CancellationToken cancellationToken)
    {
        var snapshots = new List<AgentFileSnapshot>();
        foreach (var relativePath in indexPaths.Where(IsAgentFilePath).OrderBy(path => path, StringComparer.Ordinal))
        {
            var content = await ReadIndexFileAsync(gitRoot, relativePath, cancellationToken);
            snapshots.Add(new AgentFileSnapshot(
                relativePath,
                ToFullPath(gitRoot, relativePath),
                content));
        }

        return snapshots;
    }

    private static bool IsAgentFilePath(string relativePath)
    {
        var name = Path.GetFileName(relativePath);
        return name.Equals("vc.rules.md", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ReadIndexFileAsync(
        string gitRoot,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var result = await GitCli.RunAsync(
            gitRoot,
            ["--no-pager", "show", "--no-textconv", $":./{relativePath}"],
            cancellationToken, maxOutputChars: GitStagedSnapshotProvider.MaximumTextFileBytes + 1);
        if (Encoding.UTF8.GetByteCount(result.StdOut) > GitStagedSnapshotProvider.MaximumTextFileBytes)
            throw new InvalidDataException($"Index file '{relativePath}' exceeds the 5 MiB validation limit.");
        EnsureGitSucceeded(result, $"git show index file '{relativePath}'", gitRoot);
        return result.StdOut;
    }

    private static async Task<RuleValidationResult> ValidateRuleAsync(
        string ruleText,
        List<StagedFileSnapshot> stagedFiles,
        string gitRoot,
        AgentFileSnapshot sourceAgent,
        string? commitMessage,
        bool validateCommitMessage,
        CancellationToken cancellationToken,
        GitStagedSnapshot? snapshot,
        ICommitSignatureVerifier? signatureVerifier,
        bool removedFromPolicy = false)
    {
        var ruleLower = ruleText.ToLowerInvariant();

        // First, before the substring checks below: an approval path such as 'docs/test coverage.md'
        // must never be read as some other rule.
        if (HumanSignatureRule.IsHumanVerified(ruleText))
        {
            if (!validateCommitMessage)
                return RuleValidationResult.Deferred(HumanSignatureRule.HumanVerifiedDeferredMessage);
            return await ValidateHumanSignatureAsync(commitMessage, snapshot, [], null, signatureVerifier, cancellationToken);
        }

        if (HumanSignatureRule.LooksLikeSignedApproval(ruleText))
        {
            // Unrecognized for the same reason as a lock that will not parse: with no path there is
            // nothing to compare the staged files against, so at STOP it would block every commit.
            if (!HumanSignatureRule.TryParseSignedApproval(ruleText, out var approval))
                return RuleValidationResult.Unrecognized($"UNSUPPORTED: invalid signed approval. {HumanSignatureRule.SignedApprovalSyntaxHelp}");

            var approvalSpec = new PathLockSpecification(PathLockKind.Directory, approval.RelativePath);
            if (!PathLockRule.TryResolveRepositoryPath(approvalSpec, sourceAgent.FullPath, gitRoot,
                    out var approvalPath, out var approvalError, "approval path"))
                return RuleValidationResult.Unrecognized($"UNSUPPORTED: {approvalError}.");

            // The declaring vc.rules.md is ordinary content here, unlike for locks: an approval that
            // covers it ('.') must also cover edits that would remove the approval itself.
            var touched = stagedFiles
                .Where(file => PathLockRule.Matches(approvalSpec, approvalPath, file.RelativePath,
                    file.PreviousRelativePath, sourceAgentRepositoryPath: string.Empty, GitPathComparison))
                .Select(file => file.RelativePath)
                .Distinct(GitPathComparer)
                .ToList();
            // Dropping the approval is itself a change to what protects the path. Without this, one
            // commit removes the rule without touching the path and the next changes the path freely.
            if (removedFromPolicy)
                touched.Insert(0, sourceAgent.RelativePath);
            if (touched.Count == 0)
                return RuleValidationResult.Pass($"'{approvalPath}' was not changed");
            if (!validateCommitMessage)
                return RuleValidationResult.Deferred(
                    HumanSignatureRule.SignedApprovalDeferredMessage(approvalPath, approval.Approvers));
            var subject = removedFromPolicy
                ? $"Removing or weakening the signed approval for '{approvalPath}' in {sourceAgent.RelativePath} would"
                : $"Changes to '{approvalPath}' ({string.Join(", ", touched.Take(3))}{(touched.Count > 3 ? ", ..." : string.Empty)})";
            return await ValidateHumanSignatureAsync(commitMessage, snapshot, approval.Approvers, subject,
                signatureVerifier, cancellationToken);
        }

        if (CodeQualityRule.LooksLike(ruleText))
        {
            if (!CodeQualityRule.TryParse(ruleText, out var minimumGrade))
                return RuleValidationResult.Unrecognized(
                    "UNSUPPORTED: use Code quality minimum A, B or C. C is the lowest supported minimum.");

            if (snapshot is null)
                return RuleValidationResult.Violation("UNSUPPORTED: Code quality needs a source snapshot.");

            var quality = CodeQualityRule.Evaluate(minimumGrade,
                CodeQualityRule.InScope(snapshot, sourceAgent.FullPath), cancellationToken);
            return quality.IsValid
                ? RuleValidationResult.Pass(quality.Message!)
                : RuleValidationResult.Violation(quality.Message!);
        }

        if (PathLockRule.LooksLikePathLock(ruleText))
        {
            // Unrecognized, not Violation. A lock that will not parse or resolve has no path to
            // compare the staged files against, so a violation here fires on every commit
            // regardless of what changed — and at STOP that blocks all work until vc.rules.md is
            // hand-edited, possibly the very file the lock covers. Unrecognized still surfaces
            // the rule (with UNSUPPORTED: guidance) but only ever as a warning.
            if (!PathLockRule.TryParse(ruleText, out var pathLock))
            {
                return RuleValidationResult.Unrecognized(
                    "UNSUPPORTED: path locks must use File Lock('path/to/file') or "
                    + "Directory Lock('path/to/directory').");
            }

            if (!PathLockRule.TryResolveRepositoryPath(
                    pathLock,
                    sourceAgent.FullPath,
                    gitRoot,
                    out var lockedPath,
                    out var error))
            {
                return RuleValidationResult.Unrecognized($"UNSUPPORTED: {error}.");
            }

            var lockedChanges = stagedFiles
                .Where(file => PathLockRule.Matches(
                    pathLock,
                    lockedPath,
                    file.RelativePath,
                    file.PreviousRelativePath,
                    sourceAgent.RelativePath,
                    GitPathComparison))
                .ToList();

            if (lockedChanges.Count == 0)
            {
                var targetType = pathLock.Kind == PathLockKind.File ? "file" : "directory";
                return RuleValidationResult.Pass($"Locked {targetType} '{lockedPath}' was not changed");
            }

            var changedPaths = lockedChanges
                .Select(DescribePathLockChange)
                .Distinct(GitPathComparer)
                .Take(3);
            var lockLabel = pathLock.Kind == PathLockKind.File ? "file" : "directory";
            return RuleValidationResult.Violation(
                $"Locked {lockLabel} '{lockedPath}' has {lockedChanges.Count} change(s): "
                + string.Join(", ", changedPaths));
        }

        if (ruleLower.Contains("log all file changes", StringComparison.Ordinal))
        {
            var documentedFiles = sourceAgent.DocumentedFiles(gitRoot);
            var undocumentedFiles = stagedFiles
                .Select(file => file.RelativePath)
                .Where(path => !RuleFileDocumentation.IsDeclaringFile(path, sourceAgent.FullPath, gitRoot))
                .Where(path => !documentedFiles.Contains(path))
                .ToList();

            if (undocumentedFiles.Count > 0)
            {
                var fileList = string.Join(", ", undocumentedFiles.Take(3));
                var suffix = undocumentedFiles.Count > 3
                    ? $" and {undocumentedFiles.Count - 3} more"
                    : string.Empty;
                return RuleValidationResult.Violation(
                    $"{undocumentedFiles.Count} file(s) not documented in vc.rules.md Files section: {fileList}{suffix}",
                    DescribeMissingFilesEntries(undocumentedFiles, sourceAgent));
            }

            return RuleValidationResult.Pass("All changed files requiring documentation are documented");
        }

        if (ruleLower.Contains("file changes", StringComparison.Ordinal)
            && ruleLower.Contains("lines", StringComparison.Ordinal))
        {
            var match = Regex.Match(ruleLower, @">\s*(\d+)");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var threshold))
            {
                return RuleValidationResult.Violation(
                    "UNSUPPORTED: changed-lines rule is missing a numeric '> N lines' threshold.");
            }

            var filesRequiringDocumentation = stagedFiles
                .Where(file => !RuleFileDocumentation.IsDeclaringFile(file.RelativePath, sourceAgent.FullPath, gitRoot))
                .ToList();
            var uncountableFiles = filesRequiringDocumentation
                .Where(file => file.ChangedLineCount is null)
                .Select(file => file.RelativePath)
                .ToList();
            if (uncountableFiles.Count > 0)
            {
                return RuleValidationResult.Violation(
                    $"UNSUPPORTED: Git could not count changed lines for {string.Join(", ", uncountableFiles.Take(3))} (usually binary content).");
            }

            var documentedFiles = sourceAgent.DocumentedFiles(gitRoot);
            var oversized = filesRequiringDocumentation
                .Where(file => file.ChangedLineCount > threshold)
                .Where(file => !documentedFiles.Contains(file.RelativePath))
                .ToList();
            var violations = oversized
                .Select(file => $"{file.RelativePath} ({file.ChangedLineCount} staged lines changed)")
                .ToList();

            return violations.Count == 0
                ? RuleValidationResult.Pass("All staged deltas within threshold or documented")
                : RuleValidationResult.Violation(
                    $"{violations.Count} staged file delta(s) over {threshold} lines not documented: {string.Join(", ", violations.Take(3))}",
                    DescribeMissingFilesEntries(oversized.Select(file => file.RelativePath).ToList(), sourceAgent));
        }

        if (ruleLower.Contains("cyclomatic complexity disabled", StringComparison.Ordinal))
        {
            return RuleValidationResult.Pass("Cyclomatic complexity validation is disabled by rule");
        }

        if (ruleLower.Contains("cyclomatic complexity", StringComparison.Ordinal)
            || ruleLower.Contains("complexity <", StringComparison.Ordinal))
        {
            var match = Regex.Match(ruleLower, @"<\s*(\d+)");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var maxComplexity))
            {
                return RuleValidationResult.Violation(
                    "UNSUPPORTED: complexity rule is missing a numeric '< N' threshold.");
            }

            foreach (var file in stagedFiles.Where(file => file.ExistsInIndex && IsCodeFile(file.RelativePath)))
            {
                var content = file.Content
                    ?? await ReadIndexFileAsync(gitRoot, file.RelativePath, cancellationToken);
                var complexity = EstimateCyclomaticComplexity(content);
                // The rule reads "< N": a file whose estimate is exactly N is not under N.
                if (complexity >= maxComplexity)
                {
                    return RuleValidationResult.Violation(
                        $"Staged file '{file.RelativePath}' estimated complexity {complexity} is not under {maxComplexity}");
                }
            }

            return RuleValidationResult.Pass("All staged files within complexity threshold");
        }

        if (ruleLower.Contains("skip test coverage", StringComparison.Ordinal))
        {
            return RuleValidationResult.Pass("Test coverage validation is disabled by rule");
        }

        if (ruleLower.Contains("test coverage", StringComparison.Ordinal)
            || ruleLower.Contains("coverage minimum", StringComparison.Ordinal))
        {
            var hasChangedProductionCode = stagedFiles.Any(file =>
                file.ExistsInIndex
                && IsCodeFile(file.RelativePath)
                && !FileClassifier.IsTestFile(file.RelativePath));
            if (!hasChangedProductionCode)
            {
                return RuleValidationResult.Pass(
                    "No non-test code file is staged; coverage rule is not applicable");
            }

            return RuleValidationResult.Violation(
                "UNSUPPORTED: the Git hook has no coverage report for the staged snapshot, so it cannot verify a coverage percentage.");
        }

        if (ruleLower.Contains("package file changes", StringComparison.Ordinal))
        {
            var packageFiles = stagedFiles
                .Where(file => FileClassifier.IsPackageFile(file.RelativePath))
                .Select(file => file.RelativePath)
                .ToList();

            return packageFiles.Count == 0
                ? RuleValidationResult.Pass("No package files changed")
                : RuleValidationResult.Violation(
                    $"{packageFiles.Count} package file(s) changed: {string.Join(", ", packageFiles.Take(3))}");
        }

        if (SessionShareCommitRule.IsRule(ruleText))
        {
            if (!validateCommitMessage)
                return RuleValidationResult.Deferred(SessionShareCommitRule.DeferredMessage);
            return SessionShareCommitRule.HasShareLink(commitMessage)
                ? RuleValidationResult.Pass("Commit message contains a VibeRails session sharing link")
                : RuleValidationResult.Violation(SessionShareCommitRule.MissingMessage);
        }

        if (CommitMessageWordRule.LooksLike(ruleText))
        {
            if (!CommitMessageWordRule.TryParse(ruleText, out var wordRule))
            {
                return RuleValidationResult.Unrecognized($"UNSUPPORTED: invalid commit-message word list. {CommitMessageWordRule.SyntaxHelp}");
            }

            if (!validateCommitMessage)
            {
                return RuleValidationResult.Deferred("will be checked against the final commit message by commit-msg");
            }

            var foundWords = wordRule.FindMatches(commitMessage);

            return foundWords.Count == 0
                ? RuleValidationResult.Pass("Commit message contains no forbidden words")
                : RuleValidationResult.Violation(
                    $"Commit message contains forbidden words: {string.Join(", ", foundWords)}");
        }

        return RuleValidationResult.Unrecognized(
            "UNRECOGNIZED: no validator matches this rule text, so nothing about it is being "
                + "checked. Fix the wording or remove the rule.");
    }

    // Human verified is included: a message-only commit (git commit --amend with nothing staged)
    // still records a commit, so it still needs a person's signature over its tree.
    private static bool IsCommitMessageRule(string ruleText) =>
        CommitMessageWordRule.LooksLike(ruleText)
        || SessionShareCommitRule.IsRule(ruleText)
        || HumanSignatureRule.IsHumanVerified(ruleText);

    /// <summary>
    /// Checks the <c>vibe-signature:</c> lines of the final message against the staged tree.
    /// <paramref name="approvers"/> empty means any registered key with a verified account email;
    /// otherwise the signer's verified email must be one of them. Fails closed: if viberails.ai cannot
    /// answer, the rule is violated at its declared level, because a gate that passes whenever the
    /// network is down is not a gate.
    /// </summary>
    private static async Task<RuleValidationResult> ValidateHumanSignatureAsync(
        string? commitMessage,
        GitStagedSnapshot? snapshot,
        IReadOnlyList<string> approvers,
        string? subject,
        ICommitSignatureVerifier? verifier,
        CancellationToken cancellationToken)
    {
        var treeId = snapshot?.StagedIdentity?.StagedTree;
        if (!CommitSignatureFormat.IsObjectId(treeId))
            return RuleValidationResult.Violation(
                "UNSUPPORTED: Git Guard could not determine the staged tree, so it cannot check a commit signature.");

        var request = new HumanSignatureRequest(treeId!, snapshot!.StagedIdentity!.BaseTree, approvers, subject);
        var needed = subject is null
            ? "This commit needs a person's signature"
            : $"{subject} need a signed approval from {HumanSignatureRule.DescribeApprovers(approvers)}";
        var signatures = CommitSignatureFormat.Parse(commitMessage);
        if (signatures.Count == 0)
            return RuleValidationResult.SignatureNeeded($"{needed}, and the commit message has no vibe-signature: line. {HumanSignatureRule.Guidance}", request);

        // The popup appends, so the newest signatures are last; the cap applies after the tree filter.
        var current = signatures
            .Where(signature => signature.TreeId == treeId)
            .TakeLast(CommitSignatureFormat.MaxVerifiedSignatures)
            .ToList();
        if (current.Count == 0)
            return RuleValidationResult.SignatureNeeded(
                $"{needed}. The vibe-signature: line was made for tree {signatures[^1].TreeId[..12]}, but the staged tree is "
                + $"{treeId![..12]}: the staged content changed after signing. Sign again in the Git Guard popup.", request);

        verifier ??= ViberailsCommitSignatureVerifier.Shared;
        var signers = new List<string>();
        var rejected = new List<string>();
        string? unavailable = null;
        foreach (var signature in current)
        {
            var result = await verifier.VerifyAsync(signature, cancellationToken);
            switch (result.Status)
            {
                case CommitSignatureStatus.Valid when result.SignerEmail is not null:
                    if (!signers.Contains(result.SignerEmail, StringComparer.OrdinalIgnoreCase)) signers.Add(result.SignerEmail);
                    break;
                case CommitSignatureStatus.Unavailable:
                    unavailable ??= result.Detail;
                    break;
                default:
                    rejected.Add($"key {signature.Fingerprint[..12]}: {result.Detail}");
                    break;
            }
        }

        var approvedBy = approvers.Count == 0
            ? signers.FirstOrDefault()
            : signers.FirstOrDefault(email => approvers.Contains(email, StringComparer.OrdinalIgnoreCase));
        if (approvedBy is not null)
            return RuleValidationResult.Pass(subject is null ? $"Human verified by {approvedBy}" : $"Approved by {approvedBy}");

        if (unavailable is not null)
            return RuleValidationResult.Violation(
                $"{needed}. Git Guard could not verify the signature: {unavailable}. Signatures are checked with "
                + "viberails.ai, so retry when it is reachable.");

        if (signers.Count > 0)
            return RuleValidationResult.SignatureNeeded(
                $"{needed}, but the message is signed only by {string.Join(", ", signers)}. "
                + $"Have {HumanSignatureRule.DescribeApprovers(approvers)} sign in the Git Guard popup.", request);

        return RuleValidationResult.SignatureNeeded(
            $"{needed}, and no signature in the message is valid ({string.Join("; ", rejected)}). Sign again in the Git Guard popup.",
            request);
    }

    /// <summary>
    /// Signature rules take effect with the commit after the one that adds them (VIBE-200). A rule a
    /// changed vc.rules.md declares but its committed (HEAD) text does not is taken out of this
    /// commit's policy and returned as pending; one whose level this commit raises is checked at the
    /// committed level. Otherwise introducing an approval would need its own approval: the commit that
    /// adds <c>Signed Approval('vc.rules.md', …)</c> always touches vc.rules.md. Nothing is given away.
    /// Changes staged beside a new rule could have been committed just before it with no rule at all.
    /// Taking an existing rule away is the other half, <see cref="AddCommittedSignatureRules"/>.
    /// Unchanged rule files are already committed policy. Added, copied or renamed-to files had no
    /// policy at that path, and the committed text of a renamed file applies through its old path.
    /// </summary>
    private static List<PendingSignatureRule> DeferNewSignatureRules(
        List<VcaRuleSnapshot> rules,
        List<StagedFileSnapshot> stagedFiles,
        string gitRoot)
    {
        var committedByPath = new Dictionary<string, List<(string RuleText, string Enforcement, string SourceFile)>>(GitPathComparer);
        foreach (var file in stagedFiles)
        {
            if (file.ChangeKind != GitStagedChangeKind.Deleted && IsAgentFilePath(file.RelativePath))
                committedByPath[file.RelativePath] = file.ChangeKind == GitStagedChangeKind.Modified && file.PreviousContent is { } text
                    ? ParseRules(text, file.FullPath) : [];
        }

        var pending = new List<PendingSignatureRule>();
        if (committedByPath.Count == 0)
            return pending;

        for (var index = rules.Count - 1; index >= 0; index--)
        {
            var rule = rules[index];
            if (!HumanSignatureRule.IsSignatureRule(rule.RuleText)
                || !committedByPath.TryGetValue(rule.Source.RelativePath, out var committedRules))
                continue;

            var committedLevel = committedRules
                .Where(committed => IsSameSignatureRule(committed.RuleText, rule.RuleText, rule.Source.FullPath, gitRoot))
                .Select(committed => committed.Enforcement)
                .MaxBy(EnforcementRank);
            if (committedLevel is null)
            {
                rules.RemoveAt(index);
                pending.Insert(0, new PendingSignatureRule(rule, null));
            }
            else if (EnforcementRank(rule.Enforcement) > EnforcementRank(committedLevel))
            {
                pending.Insert(0, new PendingSignatureRule(rule, committedLevel));
                rules[index] = rule with { Enforcement = committedLevel };
            }
        }

        return pending;
    }

    /// <summary>
    /// Policy is read from the staged vc.rules.md, so without this an agent could delete or weaken a
    /// signature rule in the very commit it wants to land. When a rule file changes, any signature
    /// rule its committed (HEAD) text declared is enforced at the stronger of the two levels, so
    /// removing or downgrading one needs the same signature it asks for. Rewriting one (another path
    /// or other approvers) or moving its file counts as removing it. Other rules keep the
    /// staged-policy behavior. Only the snapshot carries the committed text, so the direct MCP reader
    /// takes one whenever a vc.rules.md changes.
    /// </summary>
    private static void AddCommittedSignatureRules(
        List<VcaRuleSnapshot> rules,
        List<StagedFileSnapshot> stagedFiles,
        string gitRoot)
    {
        foreach (var file in stagedFiles)
        {
            if (file.PreviousContent is null
                || file.ChangeKind is not (GitStagedChangeKind.Modified or GitStagedChangeKind.Renamed or GitStagedChangeKind.Deleted))
                continue;
            var committedPath = file.PreviousRelativePath ?? file.RelativePath;
            if (!IsAgentFilePath(committedPath)) continue;

            var source = new AgentFileSnapshot(committedPath, ToFullPath(gitRoot, committedPath), file.PreviousContent);
            foreach (var committed in ParseRules(source.Document, source.FullPath))
            {
                if (!HumanSignatureRule.IsSignatureRule(committed.RuleText)) continue;
                var index = rules.FindIndex(rule =>
                    string.Equals(rule.Source.RelativePath, committedPath, GitPathComparison)
                    && IsSameSignatureRule(rule.RuleText, committed.RuleText, source.FullPath, gitRoot));
                if (index < 0)
                    rules.Add(new VcaRuleSnapshot(committed.RuleText, committed.Enforcement, source, RemovedFromPolicy: true));
                else if (EnforcementRank(committed.Enforcement) > EnforcementRank(rules[index].Enforcement))
                    rules[index] = rules[index] with { Enforcement = committed.Enforcement, RemovedFromPolicy = true };
            }
        }
    }

    /// <summary>
    /// Whether two lines of one vc.rules.md ask for the same signature: both Human verified, or
    /// approvals of the same repository path by the same approvers, however the line is spaced,
    /// quoted or ordered. Anything that does not parse compares as text.
    /// </summary>
    private static bool IsSameSignatureRule(string left, string right, string sourceFullPath, string gitRoot)
    {
        if (HumanSignatureRule.IsHumanVerified(left) || HumanSignatureRule.IsHumanVerified(right))
            return HumanSignatureRule.IsHumanVerified(left) && HumanSignatureRule.IsHumanVerified(right);

        if (HumanSignatureRule.TryParseSignedApproval(left, out var leftApproval)
            && HumanSignatureRule.TryParseSignedApproval(right, out var rightApproval)
            && PathLockRule.TryResolveRepositoryPath(new PathLockSpecification(PathLockKind.Directory, leftApproval.RelativePath),
                sourceFullPath, gitRoot, out var leftPath, out _, "approval path")
            && PathLockRule.TryResolveRepositoryPath(new PathLockSpecification(PathLockKind.Directory, rightApproval.RelativePath),
                sourceFullPath, gitRoot, out var rightPath, out _, "approval path"))
        {
            return string.Equals(leftPath, rightPath, GitPathComparison)
                && leftApproval.Approvers.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(rightApproval.Approvers);
        }

        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static int EnforcementRank(string enforcement) => enforcement switch
    {
        "STOP" => 3,
        "COMMIT" => 2,
        "WARN" => 1,
        _ => 0
    };

    private static string DescribePathLockChange(StagedFileSnapshot file)
    {
        if (file.ChangeKind == GitStagedChangeKind.Renamed
            && !string.IsNullOrWhiteSpace(file.PreviousRelativePath))
        {
            return $"{file.PreviousRelativePath} -> {file.RelativePath} (renamed)";
        }

        var kind = file.ChangeKind == GitStagedChangeKind.Unknown
            ? "changed"
            : file.ChangeKind.ToString().ToLowerInvariant();
        return $"{file.RelativePath} ({kind})";
    }

    private static HashSet<string> ParseDocumentedFiles(
        AgentFileSnapshot agentFile,
        string gitRoot)
    {
        var documentedFiles = new HashSet<string>(GitPathComparer);
        var sourceDirectory = Path.GetDirectoryName(agentFile.FullPath) ?? gitRoot;
        var root = Path.GetFullPath(gitRoot);

        foreach (var line in GetFilesSectionEntries(agentFile.Content))
        {
            try
            {
                // vc.rules.md paths are relative to the directory containing that vc.rules.md.
                var fullPath = Path.GetFullPath(Path.Combine(
                    sourceDirectory,
                    line.Replace('/', Path.DirectorySeparatorChar)));
                var relativePath = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
                if (!relativePath.Equals("..", StringComparison.Ordinal)
                    && !relativePath.StartsWith("../", StringComparison.Ordinal))
                {
                    documentedFiles.Add(NormalizeGitPath(relativePath));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Log.Warning(ex, "Ignoring invalid Files entry {Entry} from {AgentFile}", line, agentFile.RelativePath);
            }
        }

        return documentedFiles;
    }

    private static IEnumerable<string> GetFilesSectionEntries(string content)
    {
        var inFilesSection = false;
        foreach (var line in content.TrimStart('\uFEFF').Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("## Files", StringComparison.OrdinalIgnoreCase))
            {
                inFilesSection = true;
                continue;
            }

            if (inFilesSection && trimmed.StartsWith("##", StringComparison.Ordinal))
            {
                yield break;
            }

            if (!inFilesSection || trimmed.Length == 0)
            {
                continue;
            }

            var entry = trimmed.TrimStart('-', '*', ' ').Trim();
            var linkMatch = Regex.Match(entry, @"\]\(([^)]+)\)");
            if (linkMatch.Success)
            {
                entry = linkMatch.Groups[1].Value;
            }

            entry = entry.Trim('`');
            var descriptionSeparator = entry.IndexOf(": ", StringComparison.Ordinal);
            if (descriptionSeparator >= 0)
            {
                entry = entry[..descriptionSeparator].Trim();
            }

            if (entry.Length > 0)
            {
                yield return entry;
            }
        }
    }

    private static List<StagedFileSnapshot> GetScopedFiles(
        IReadOnlyList<StagedFileSnapshot> stagedFiles,
        string sourceFile,
        string gitRoot)
    {
        var root = Path.GetFullPath(gitRoot);
        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(sourceFile)) ?? root;
        var relativeDirectory = Path.GetRelativePath(root, sourceDirectory).Replace('\\', '/');

        if (relativeDirectory == ".")
        {
            return stagedFiles.ToList();
        }

        if (relativeDirectory.Equals("..", StringComparison.Ordinal)
            || relativeDirectory.StartsWith("../", StringComparison.Ordinal))
        {
            return [];
        }

        var prefix = relativeDirectory.TrimEnd('/') + "/";
        return stagedFiles
            .Where(file => file.RelativePath.StartsWith(prefix, GitPathComparison)
                || file.PreviousRelativePath?.StartsWith(prefix, GitPathComparison) == true)
            .ToList();
    }

    private static string GetRuleSourceId(string sourceFile, string gitRoot)
    {
        return GetRuleSourcePath(sourceFile, gitRoot).Replace('/', '-');
    }

    private static string GetRuleSourcePath(string sourceFile, string gitRoot) =>
        NormalizeGitPath(Path.GetRelativePath(gitRoot, sourceFile).Replace('\\', '/'));

    /// <summary>
    /// What to do next, said to whoever reads the transcript: a person at Git Guard's window or an
    /// agent reading <c>validate_vca</c>. A blocked finding names the rule's file and line, because
    /// "fix it or bypass it" is no help to someone who has forgotten which file declared the rule
    /// or which level accepts a reason (VIBE-331). Never suggest <c>--no-verify</c> here: it skips
    /// every hook, not just this rule.
    /// </summary>
    private static string BuildFindingGuidance(
        VcaRuleFindingKind kind,
        string reason,
        string sourcePath,
        string? location = null,
        string? fixHint = null)
    {
        if (reason.StartsWith("UNSUPPORTED:", StringComparison.OrdinalIgnoreCase))
        {
            return $"Git Guard cannot evaluate this rule as written. Update or disable it in {sourcePath}, or replace it with a supported rule before committing.";
        }

        var fix = fixHint ?? "Fix the issue.";
        return kind switch
        {
            VcaRuleFindingKind.Warning => fixHint is null
                ? "Review this finding before committing. WARN rules do not block the commit."
                : $"{fixHint} WARN rules do not block the commit.",
            VcaRuleFindingKind.Deferred =>
                "No pre-commit action is required. This rule will run against the final commit message.",
            VcaRuleFindingKind.AcknowledgmentRequired => fixHint is null
                ? "Fix the issue, or include the shown acknowledgment token and a meaningful reason in the final commit message."
                : $"{fixHint} Or include the shown acknowledgment token and a meaningful reason in the final commit message.",
            VcaRuleFindingKind.Blocked =>
                $"{fix} For a deliberate change, edit or lower the rule at {location ?? sourcePath} (COMMIT lets a commit "
                    + "through with a reason in its message), or have a person sign an exception with a reason using an "
                    + "Account settings > Keys key; an agent requests one with request_stop_bypass. A plain acknowledgment cannot bypass STOP.",
            _ => "Review this finding before committing."
        };
    }

    /// <summary>
    /// "path line N" for a rule the staged vc.rules.md declares. A rule enforced from the committed
    /// policy (removed or weakened in this commit) has no line in the staged file, so it gets the path.
    /// </summary>
    private static string DescribeRuleLocation(VcaRuleSnapshot rule, string sourcePath)
    {
        if (rule.RemovedFromPolicy)
            return sourcePath + " (as committed)";
        var line = rule.Source.Document.Rules
            .FirstOrDefault(located => string.Equals(located.Rule.RuleText, rule.RuleText, StringComparison.Ordinal)
                && string.Equals(located.Rule.Enforcement, rule.Enforcement, StringComparison.Ordinal));
        return line is null ? sourcePath : $"{sourcePath} line {line.LineIndex + 1}";
    }

    /// <summary>
    /// The Files lines a documentation rule wants, written the way the reader resolves them:
    /// relative to the directory of the vc.rules.md that declares the rule.
    /// </summary>
    private static string DescribeMissingFilesEntries(IReadOnlyList<string> repositoryPaths, AgentFileSnapshot sourceAgent)
    {
        const int shown = 5;
        var directory = sourceAgent.RelativePath.Replace('\\', '/');
        var slash = directory.LastIndexOf('/');
        var prefix = slash < 0 ? "" : directory[..(slash + 1)];
        var entries = repositoryPaths
            .Select(path => prefix.Length > 0 && path.StartsWith(prefix, GitPathComparison) ? path[prefix.Length..] : path)
            .ToList();
        if (entries.Count == 1)
            return $"Add \"- {entries[0]}: what changed\" under ## Files in {sourceAgent.RelativePath}.";
        var more = entries.Count > shown ? $" and {entries.Count - shown} more" : "";
        return $"Add one \"- path: what changed\" line per file under ## Files in {sourceAgent.RelativePath}: "
            + string.Join(", ", entries.Take(shown)) + more + ".";
    }

    // Every git invocation here goes through GitCli, the one helper with the no-shell, kill-on-timeout,
    // closed-stdin, fsmonitor-off discipline. There is deliberately no second git-spawn path in this file.
    private static void EnsureGitSucceeded(
        GitCliResult result,
        string operation,
        string gitRoot)
    {
        if (result.TimedOut)
        {
            throw new TimeoutException(
                $"{operation} timed out after {(int)GitCli.DefaultTimeout.TotalSeconds} seconds in {gitRoot}.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{operation} failed with exit code {result.ExitCode} in {gitRoot}: {result.StdErr.Trim()}");
        }
    }

    private static IEnumerable<string> SplitNullDelimited(string output) =>
        output.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static string NormalizeGitPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static string ToFullPath(string gitRoot, string relativePath) =>
        Path.GetFullPath(Path.Combine(
            gitRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static bool IsCodeFile(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".cs" or ".fs" or ".vb"
            or ".js" or ".jsx" or ".ts" or ".tsx"
            or ".py" or ".java" or ".kt" or ".kts"
            or ".go" or ".rb" or ".rs"
            or ".cpp" or ".cc" or ".cxx" or ".c" or ".h" or ".hpp"
            or ".php" or ".swift" or ".scala";
    }

    private static int EstimateCyclomaticComplexity(string content)
    {
        // Simple estimation based on decision points
        var keywords = new[] { "if", "else", "while", "for", "foreach", "switch", "case", "catch", "&&", "||", "?" };
        int complexity = 1;
        foreach (var keyword in keywords)
        {
            var escapedKeyword = Regex.Escape(keyword);
            var pattern = keyword is "&&" or "||"
                ? escapedKeyword
                : $@"\b{escapedKeyword}\b";
            complexity += Regex.Matches(content, pattern, RegexOptions.IgnoreCase).Count;
        }
        return complexity;
    }

    private static string GenerateRuleSlug(string ruleName)
    {
        var slug = ruleName.ToLowerInvariant()
            .Replace("require ", "")
            .Replace("minimum ", "")
            .Replace("cyclomatic ", "")
            .Replace("complexity ", "complexity-")
            .Replace("test coverage", "test-coverage")
            .Replace("file changes", "file-changes")
            .Replace("log all", "log-all")
            .Replace(" > ", "-over-")
            .Replace(" < ", "-under-")
            .Replace(" ", "-")
            .Replace("%", "")
            .Trim('-');

        while (slug.Contains("--"))
        {
            slug = slug.Replace("--", "-");
        }

        return slug;
    }
}

internal sealed record VcaToolValidationReport(
    string Output,
    bool HasError,
    bool HasStopViolation,
    IReadOnlyList<string> RequiredAcknowledgments,
    int StagedFileCount,
    int ApplicableRuleCount,
    IReadOnlyList<VcaRuleFinding> Findings,
    IReadOnlyList<VcaRuleViolation>? Violations = null)
{
    public static VcaToolValidationReport Pass(
        string output,
        int stagedFileCount = 0,
        int applicableRuleCount = 0) =>
        new(
            output,
            HasError: false,
            HasStopViolation: false,
            RequiredAcknowledgments: [],
            StagedFileCount: stagedFileCount,
            ApplicableRuleCount: applicableRuleCount,
            Findings: []);
}
