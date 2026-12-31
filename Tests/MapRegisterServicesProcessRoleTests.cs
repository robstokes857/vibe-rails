using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VibeRails;
using VibeRails.Jobs;
using VibeRails.Services.Jobs;
using VibeRails.Services.Diagnostics;
using VibeRails.Services.Terminal;
using VibeRails.Services.Terminal.Consumers;
using Xunit;

namespace Tests;

public sealed class MapRegisterServicesProcessRoleTests
{
    public static TheoryData<string[], bool> ProcessRoles => new()
    {
        { [], true },
        { ["--web"], true },
        { ["--git-guard"], true },
        { ["--vs-code-v1"], true },
        { ["--vs-code-v1", "--owner-pid", "42"], true },
        { ["--vs-code-v1", "--owner-pid=42"], true },
        { ["--vs-code-v1", "--parent-pid", "42"], false },
        { ["--vs-code-v1", "--parent-pid=42"], false },
        { ["--env", "nightly", "--workdir", @"C:\source\repo"], false },
        // The catastrophic misclassification: a spawned Automation run that counted as an
        // active root would start scheduling — every job terminal enqueueing more job terminals.
        { ["--env", "nightly", "--workdir", @"C:\source\repo", "--job-run", "run-1"], false },
        // Script-only Automation runs omit --env but are still execution children, never roots.
        { ["--workdir", @"C:\source\repo", "--job-run", "run-1"], false },
        { ["--launch-run", "run-1", "--workdir", @"C:\source\repo"], false },
        { ["--launch-run"], false },
    };

    [Theory]
    [MemberData(nameof(ProcessRoles))]
    public void IsActiveRootBackendProcess_ClassifiesSupportedProcessRoles(
        string[] args,
        bool expected)
    {
        Assert.Equal(expected, MapRegisterServices.IsActiveRootBackendProcess(args));
    }

    /// <summary>
    /// Route mapping reads this singleton instead of re-deriving the role from
    /// <see cref="Environment.GetCommandLineArgs"/>, which is a different array than the one
    /// Register is handed. Publishing it is what keeps "is this route mapped" and "is its service
    /// registered" from ever being able to disagree.
    /// </summary>
    [Theory]
    [MemberData(nameof(ProcessRoles))]
    public void Register_PublishesTheResolvedProcessRole(string[] args, bool expectedActiveRoot)
    {
        var services = new ServiceCollection();
        MapRegisterServices.Register(services, args, "http://127.0.0.1:12345");
        using var provider = services.BuildServiceProvider();

        var role = provider.GetRequiredService<ProcessRole>();

        Assert.Equal(expectedActiveRoot, role.IsActiveRootBackend);
        Assert.Equal(MapRegisterServices.IsTerminalTabChildProcess(args), role.IsTerminalTabChild);
    }

    [Theory]
    [MemberData(nameof(ProcessRoles))]
    public void Register_HostsSessionDataDrainOnlyInActiveRootProcesses(
        string[] args,
        bool expectedActiveRoot)
    {
        var services = new ServiceCollection();

        MapRegisterServices.Register(services, args, "http://127.0.0.1:12345");

        var registrations = services.Count(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(SessionDataDrainJob));
        Assert.Equal(expectedActiveRoot ? 1 : 0, registrations);
        foreach (var job in new[] { typeof(DataRetentionJob), typeof(BoardHistoryRetentionJob), typeof(SearchIndexMaintenanceJob), typeof(ConversationTitleJob), typeof(RunbookRepoCheckJob) })
            Assert.Equal(expectedActiveRoot ? 1 : 0, services.Count(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == job));
    }

    // Signing in, switching accounts or removing the key happens in one root. Every other backend,
    // the tab children that run the CLIs included, has to follow the saved key or it keeps
    // uploading with the previous one until it is restarted.
    [Theory]
    [MemberData(nameof(ProcessRoles))]
    public async Task Register_FollowsTheSavedAccountInEveryBackendProcess(string[] args, bool expectedActiveRoot)
    {
        _ = expectedActiveRoot;
        var services = new ServiceCollection();
        MapRegisterServices.Register(services, args, "http://127.0.0.1:12345");
        // The follower resets the HTTP relay, which the container can only dispose asynchronously.
        await using var provider = services.BuildServiceProvider();

        var follower = provider.GetRequiredService<VibeRails.Services.Integrations.VibeCodeRemote.SavedAccountFollower>();
        Assert.Contains(services, item => item.ServiceType == typeof(IHostedService) && item.ImplementationFactory is not null);

        // This test host never ran startup, so nothing here may read the developer's settings file.
        Assert.False(follower.Check());
    }

    [Fact]
    public async Task RetiredJobTick_IsRecognizedButPerformsNoWork()
    {
        Assert.True(JobTickProcessHost.IsRequested(["--job-tick"]));
        Assert.Equal(0, await JobTickProcessHost.RunAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(ProcessRoles))]
    public void Register_HostsFeatureLogOnlyInActiveRootProcesses(
        string[] args,
        bool expectedActiveRoot)
    {
        var services = new ServiceCollection();
        MapRegisterServices.Register(services, args, "http://127.0.0.1:12345");

        Assert.Equal(expectedActiveRoot, services.Any(item => item.ServiceType == typeof(FeatureLogService)));
        Assert.Equal(expectedActiveRoot, services.Any(item => item.ServiceType == typeof(IFeatureLogReader)));
        Assert.Equal(expectedActiveRoot, services.Any(item => item.ServiceType == typeof(IDiagnosticLogReader)));
        var writer = Assert.Single(services, item => item.ServiceType == typeof(IFeatureLog));
        if (!expectedActiveRoot)
            Assert.Same(NullFeatureLog.Instance, writer.ImplementationInstance);
    }

    [Fact]
    public void AutomationConsumer_IsOneLazySingletonAcrossScopes()
    {
        var services = new ServiceCollection();
        MapRegisterServices.Register(
            services,
            ["--env", "nightly", "--job-run", "run-1"],
            "http://127.0.0.1:12345");
        using var provider = services.BuildServiceProvider();

        var rootInstance = provider.GetRequiredService<IAutomationConsumer>();
        using var scope = provider.CreateScope();
        var scopedInstance = scope.ServiceProvider.GetRequiredService<IAutomationConsumer>();

        Assert.Same(rootInstance, scopedInstance);
        Assert.IsType<AutomationConsumer>(rootInstance);
        Assert.False(((AutomationConsumer)rootInstance).TimerStarted);
    }
}
