using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VibeRails;
using Xunit;

namespace Tests;

/// <summary>
/// A Development host (Debug from Visual Studio) builds its service provider with ValidateOnBuild and
/// ValidateScopes; a Release host does neither. VIBE-398 registered the singleton
/// BoardResearchService over the scoped BoardSearchService: installed builds ran, and Debug refused to start.
/// </summary>
public sealed class MapRegisterServicesValidationTests
{
    [Fact]
    public void RootRegistration_PassesDevelopmentHostValidation()
    {
        // ValidateOnBuild checks each type-activated registration's constructor without invoking
        // factories, so no database, model or network is opened.
        var services = new ServiceCollection();
        // What the web host itself supplies.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, Microsoft.Extensions.Hosting.Internal.ApplicationLifetime>();
        MapRegisterServices.Register(services, [], "http://127.0.0.1:12345");

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true,
        });

        Assert.Contains(services, d => d.ServiceType == typeof(VibeRails.Services.Board.Research.BoardResearchService));
    }
}
