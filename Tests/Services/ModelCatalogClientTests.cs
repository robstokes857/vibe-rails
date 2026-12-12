using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using VibeRails.Services;
using VibeRails.Services.LlmClis;
using Xunit;

namespace Tests.Services;

public sealed class ModelCatalogClientTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Handler : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public string Body = "{\"version\":1,\"revision\":1,\"models\":[{\"cli\":\"codex\",\"value\":\"gpt-67\",\"label\":\"Codex 67\"}]}";
        public TaskCompletionSource? Pause;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal(ModelCatalogClient.Endpoint, request.RequestUri!.AbsoluteUri);
            Assert.Empty(request.Headers);
            if (Pause is not null) await Pause.Task.WaitAsync(ct);
            return new(Status) { Content = new StringContent(Body) };
        }
    }

    [Fact]
    public async Task Memory_and_persistent_cache_limit_reads_across_restarts_and_retain_good_data_on_failure()
    {
        var stored = (string?)null;
        var global = new Mock<IGlobalCache>();
        global.Setup(g => g.GetAsync(ModelCatalogClient.CacheKey)).ReturnsAsync(() => stored);
        global.Setup(g => g.SetAsync(ModelCatalogClient.CacheKey, It.IsAny<string>()))
            .Callback<string, string>((_, json) => stored = json).Returns(Task.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(global.Object).BuildServiceProvider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        using var handler = new Handler();
        var clock = new Clock();
        var service = new ModelCatalogClient(handler, services.GetRequiredService<IServiceScopeFactory>(), memory, clock)
            { LaunchSpeeds = new(() => stored, clock) };
        Assert.Equal("gpt-67", Assert.Single((await service.GetAsync())!.Models).Value);
        await service.GetAsync();
        global.Verify(g => g.GetAsync(ModelCatalogClient.CacheKey), Times.Once);
        Assert.Equal(1, handler.Calls);
        memory.Remove(ModelCatalogClient.CacheKey);
        var restarted = new ModelCatalogClient(handler, services.GetRequiredService<IServiceScopeFactory>(), memory, clock)
            { LaunchSpeeds = new(() => stored, clock) };
        await restarted.GetAsync();
        Assert.Equal(1, handler.Calls);
        clock.Now += TimeSpan.FromHours(1);
        handler.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(1, (await restarted.GetAsync())!.Revision);
        await restarted.GetAsync();
        Assert.Equal(2, handler.Calls);
        clock.Now += TimeSpan.FromMinutes(5);
        handler.Status = HttpStatusCode.OK; handler.Body = "{\"version\":999,\"revision\":2,\"models\":[]}";
        Assert.Equal(1, (await restarted.GetAsync())!.Revision);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Managed_speeds_override_bundled_values_and_survive_a_cold_launch_and_bad_refresh()
    {
        string? stored = null;
        var global = new Mock<IGlobalCache>();
        global.Setup(g => g.GetAsync(ModelCatalogClient.CacheKey)).ReturnsAsync(() => stored);
        global.Setup(g => g.SetAsync(ModelCatalogClient.CacheKey, It.IsAny<string>()))
            .Callback<string, string>((_, json) => stored = json).Returns(Task.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(global.Object).BuildServiceProvider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var clock = new Clock();
        using var handler = new Handler { Body = """
            {"version":1,"revision":3,"models":[
              {"cli":"codex","value":"gpt-67","label":"New","speeds":["ultrafast"]},
              {"cli":"codex","value":"gpt-6-astra","label":"Astra","speeds":[]},
              {"cli":"codex","value":"gpt-6-luna","label":"Luna"}]}
            """ };
        var service = new ModelCatalogClient(handler, services.GetRequiredService<IServiceScopeFactory>(), memory, clock)
            { LaunchSpeeds = new(() => stored, clock) };
        await service.GetAsync(TestContext.Current.CancellationToken);
        var cold = new CodexSpeedCatalog(() => stored, clock);
        foreach (var rules in new[] { service.LaunchSpeeds, cold })
        {
            Assert.True(CodexModelCapabilities.SupportsSpeed("gpt-67", "ultrafast", rules));
            Assert.False(CodexModelCapabilities.SupportsSpeed("gpt-67", "fast", rules));
            Assert.False(CodexModelCapabilities.SupportsSpeed("gpt-6-astra", "ultrafast", rules));
            Assert.False(CodexModelCapabilities.SupportsSpeed("GPT-6-ASTRA", "ultrafast", rules));
            Assert.True(CodexModelCapabilities.SupportsSpeed("GPT-67", "ultrafast", rules));
            Assert.True(CodexModelCapabilities.SupportsSpeed("gpt-6-luna", "fast", rules));
        }
        handler.Body = """{"version":1,"revision":4,"models":[{"cli":"codex","value":"gpt-67","label":"New","speeds":["turbo"]}]}""";
        clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(3, (await service.GetAsync(TestContext.Current.CancellationToken))!.Revision);
        Assert.True(CodexModelCapabilities.SupportsSpeed("gpt-67", "ultrafast", service.LaunchSpeeds));
        Assert.False(ModelCatalogClient.Valid(new(1, 4, [new("codex", "x", "X", ["fast", "fast"])])));
        Assert.False(ModelCatalogClient.Valid(new(1, 4, [new("claude", "x", "X", ["fast"])])));
    }

    [Fact]
    public void Case_variants_with_and_without_managed_tiers_still_make_an_alias_ambiguous()
    {
        var rules = new CodexSpeedCatalog(() => null, new Clock());
        var withTiers = new ModelName("codex", "GPT-67", "Fast", ["fast"]);
        var withoutTiers = new ModelName("codex", "gpt-67", "Default");
        foreach (var models in new[] { new[] { withTiers, withoutTiers }, new[] { withoutTiers, withTiers } })
        {
            rules.Apply(new(1, 1, models));
            Assert.True(CodexModelCapabilities.SupportsSpeed("GPT-67", "fast", rules));
            Assert.False(CodexModelCapabilities.SupportsSpeed("gpt-67", "fast", rules));
            Assert.False(CodexModelCapabilities.SupportsSpeed("Gpt-67", "fast", rules));
        }
    }

    [Fact]
    public async Task A_newer_catalog_seen_at_launch_also_wins_over_the_picker_memory_cache()
    {
        string? stored = null;
        var clock = new Clock();
        var global = new Mock<IGlobalCache>();
        global.Setup(g => g.GetAsync(ModelCatalogClient.CacheKey)).ReturnsAsync(() => stored);
        global.Setup(g => g.SetAsync(ModelCatalogClient.CacheKey, It.IsAny<string>()))
            .Callback<string, string>((_, json) => stored = json).Returns(Task.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(global.Object).BuildServiceProvider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        using var handler = new Handler();
        var service = new ModelCatalogClient(handler, services.GetRequiredService<IServiceScopeFactory>(), memory, clock)
            { LaunchSpeeds = new(() => stored, clock) };
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(1, (await service.GetAsync(ct))!.Revision);
        // Another backend publishes revision 2 during the picker's one-minute cache period.
        stored = System.Text.Json.JsonSerializer.Serialize(new CachedModelCatalog(
            new(1, 2, [new("codex", "gpt-67", "New", ["fast"])]), clock.Now.AddHours(1)),
            VibeRails.DTOs.AppJsonSerializerContext.Default.CachedModelCatalog);
        clock.Now += TimeSpan.FromSeconds(6);
        Assert.True(CodexModelCapabilities.SupportsSpeed("gpt-67", "fast", service.LaunchSpeeds));
        Assert.Equal(2, (await service.GetAsync(ct))!.Revision);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_request_and_bad_initial_data_returns_fallback()
    {
        using var handler = new Handler { Pause = new(TaskCreationOptions.RunContinuationsAsynchronously), Body = "{}" };
        var global = new Mock<IGlobalCache>();
        global.Setup(g => g.SetAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(global.Object).BuildServiceProvider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var clock = new Clock();
        var service = new ModelCatalogClient(handler, services.GetRequiredService<IServiceScopeFactory>(), memory, clock)
            { LaunchSpeeds = new(() => null, clock) };
        using var cts = new CancellationTokenSource();
        var cancelled = service.GetAsync(cts.Token);
        var waiting = service.GetAsync();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        handler.Pause.SetResult();
        Assert.Null(await waiting);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void New_model_names_do_not_require_local_catalog_membership_to_launch()
    {
        var args = BaseLlmOptionsBuilder.BuildArguments(LLM.Codex, new("gpt-67"));
        Assert.Equal(new[] { "--model", "gpt-67" }, args);
        Assert.False(ModelCatalogClient.Valid(new(1, 1, [new("codex", "--help", "bad")])));
    }
}
