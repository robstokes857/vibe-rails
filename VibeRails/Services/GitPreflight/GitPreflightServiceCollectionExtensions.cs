using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VibeRails.DB;
using VibeRails.Services.VCA;
using VibeRails.Services.VCA.Hooks;

namespace VibeRails.Services.GitPreflight;

public static class GitPreflightServiceCollectionExtensions
{
    /// <summary>Registers snapshot readers without starting preflight, Jobs or Board services.</summary>
    public static IServiceCollection AddGitSnapshots(this IServiceCollection services)
    {
        services.TryAddSingleton<GitStagedSnapshotProvider>();
        services.TryAddSingleton<IGitStagedSnapshotProvider>(provider =>
            provider.GetRequiredService<GitStagedSnapshotProvider>());
        services.TryAddSingleton<IGitWorkingTreeSnapshotProvider>(provider =>
            provider.GetRequiredService<GitStagedSnapshotProvider>());
        return services;
    }

    public static IServiceCollection AddGitPreflight(this IServiceCollection services)
    {
        services.AddSingleton<IVcaHookValidationService, VcaRulesHookValidationService>();
        // Human verified / Signed Approval ask viberails.ai who signed. Tests replace this.
        // A container-owned instance: the container disposes it, so it must not be the static Shared one.
        services.TryAddSingleton<ICommitSignatureVerifier, ViberailsCommitSignatureVerifier>();
        services.AddGitSnapshots();
        services.TryAddSingleton<VibeRails.Services.Board.CodeQualityExemptionService>();
        services.AddSingleton<VibeRails.Services.Board.BoardCheckService>();
        services.AddSingleton<IGitPreflightStep, VcaPreflightStep>();
        services.AddSingleton<IGitPreflightStep, MintLintPreflightStep>();
        // Resolves the decoy store when the host registered one; without it the step is skipped.
        services.AddSingleton<IGitPreflightStep>(sp => new DecoyPreflightStep(sp.GetService<IDecoyStore>()));
        services.AddSingleton<IGitPreflightStep, AutomatedWorkflowsPreflightStep>();
        services.AddSingleton<IGitPreflightPipeline, GitPreflightPipeline>();
        return services;
    }
}

public interface IJobStoreAccessor
{
    IJobStore GetRequiredStore();
}

internal sealed class ServiceProviderJobStoreAccessor(IServiceProvider services) : IJobStoreAccessor
{
    public IJobStore GetRequiredStore() => services.GetRequiredService<IJobStore>();
}
