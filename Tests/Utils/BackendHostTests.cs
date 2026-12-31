using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VibeRails.Utils;
using Xunit;

namespace Tests.Utils;

/// <summary>
/// The backend is started inside a project folder. Nothing in that folder may configure the host
/// or add a listener (VIBE-310): configuration files come from the install directory only, and
/// endpoints come from code only.
/// </summary>
public sealed class BackendHostTests : IDisposable
{
    private readonly string _install = Path.Combine(Path.GetTempPath(), "vb-backend-host-" + Guid.NewGuid().ToString("N"));

    public BackendHostTests()
    {
        Directory.CreateDirectory(_install);
        File.WriteAllText(Path.Combine(_install, "appsettings.json"),
            """{ "VibeRails": { "FrontendUrl": "https://viberails.ai", "InstallDirName": ".vibe_rails" } }""");
    }

    public void Dispose()
    {
        try { Directory.Delete(_install, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ConfigurationFilesComeFromTheInstallDirectoryOnlyAndAreReadOnce()
    {
        var builder = BackendHost.CreateBuilder([], _install);

        Assert.Equal(Path.TrimEndingDirectorySeparator(_install), Path.TrimEndingDirectorySeparator(builder.Environment.ContentRootPath));
        var files = builder.Configuration.Sources.OfType<JsonConfigurationSource>().ToArray();
        Assert.NotEmpty(files);
        Assert.All(files, file =>
        {
            Assert.False(file.ReloadOnChange);
            var root = Assert.IsType<PhysicalFileProvider>(file.FileProvider).Root;
            Assert.Equal(Path.TrimEndingDirectorySeparator(_install), Path.TrimEndingDirectorySeparator(root));
        });
        Assert.Equal("https://viberails.ai", builder.Configuration["VibeRails:FrontendUrl"]);
    }

    [Fact]
    public void TheCurrentDirectoryIsNotTheContentRoot()
    {
        // The test host's own directory stands in for "the project the user opened".
        var builder = BackendHost.CreateBuilder([], _install);

        Assert.NotEqual(
            Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()),
            Path.TrimEndingDirectorySeparator(builder.Environment.ContentRootPath));
        Assert.DoesNotContain(builder.Configuration.Sources.OfType<FileConfigurationSource>(), source =>
            source.FileProvider is PhysicalFileProvider provider
            && Path.TrimEndingDirectorySeparator(provider.Root) == Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()));
    }

    [Fact]
    public void AnInstallFileKeyCannotBeOverriddenByAnEarlierSource()
    {
        // Arguments stand in for every source that precedes the install file (environment included).
        var builder = BackendHost.CreateBuilder(["--VibeRails:FrontendUrl=https://elsewhere.example"], _install);

        Assert.Equal("https://viberails.ai", builder.Configuration["VibeRails:FrontendUrl"]);
    }

    [Fact]
    public async Task AKestrelEndpointInConfigurationAddsNoListener()
    {
        var builder = BackendHost.CreateBuilder([], _install);
        builder.Logging.ClearProviders();
        using var loopback = PortFinder.Reserve();
        var port = loopback.Port;
        builder.Services.Configure<SocketTransportOptions>(loopback.Configure);
        var extra = PortFinder.FindOpenPort();
        // What an environment variable or a stray settings file would contribute.
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kestrel:Endpoints:Extra:Url"] = $"http://127.0.0.1:{extra}"
        });
        builder.WebHost.ConfigureKestrel(options => BackendHost.ListenOnLoopbackOnly(options, port));

        await using var app = builder.Build();
        app.MapGet("/", () => "ready");
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            var only = Assert.Single(addresses);
            Assert.Equal($"http://localhost:{port}", only);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            Assert.Equal("ready", await client.GetStringAsync($"http://127.0.0.1:{port}/", TestContext.Current.CancellationToken));
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void ConcurrentStartsCannotClaimTheSamePortBeforeKestrelStarts()
    {
        using var first = PortFinder.Reserve();
        using var next = PortFinder.Reserve(first.Port);
        Assert.True(next.Port > first.Port);
        Assert.Throws<InvalidOperationException>(() => PortFinder.Reserve(first.Port, first.Port));

        var options = new SocketTransportOptions();
        first.Configure(options);
        Assert.Throws<SocketException>(() => options.CreateBoundListenSocket(new IPEndPoint(IPAddress.Any, first.Port)));
        Assert.Throws<SocketException>(() => options.CreateBoundListenSocket(new IPEndPoint(IPAddress.Loopback, next.Port)));
    }

    [Fact]
    public void ConflictOnIpv6AlsoSkipsThePortAndReleasesTheIpv4Probe()
    {
        if (!Socket.OSSupportsIPv6) return;
        using var occupied = new TcpListener(IPAddress.IPv6Loopback, 0);
        try { occupied.Start(); }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressNotAvailable) { return; }

        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        Assert.Throws<InvalidOperationException>(() => PortFinder.Reserve(port, port));
        using var ipv4 = new TcpListener(IPAddress.Loopback, port);
        ipv4.Start();
    }

    [Fact]
    public void ProgramBuildsItsHostThroughBackendHost()
    {
        var program = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "VibeRails", "Program.cs"));

        Assert.Contains("BackendHost.CreateBuilder(args, exeDirectory)", program, StringComparison.Ordinal);
        Assert.Contains("PortFinder.Reserve()", program, StringComparison.Ordinal);
        Assert.Contains("Configure<SocketTransportOptions>(loopback.Configure)", program, StringComparison.Ordinal);
        Assert.Contains("BackendHost.ListenOnLoopbackOnly(options, port)", program, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"WebApplication\s*\.\s*Create\w*Builder\s*\("), program);
        Assert.DoesNotMatch(new Regex(@"\.Listen(?:Localhost|AnyIP|UnixSocket)?\s*\("), program);
        Assert.DoesNotContain("AddJsonFile", program, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VibeRails.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
