namespace VibeRails.Services.Integrations.VibeCodeRemote;

/// <summary>
/// Scaffold for hosted search. Query transmission, authentication and response mapping
/// are not implemented yet; this service is not registered for application use.
/// </summary>
public class BetterSearchService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<BetterSearchService> _logger;
    private readonly IClientAPIKeyService _clientAPIKeyService;
    private const string SearchUrl = "https://www.viberails.ai/private/api/v1/BetterSearch";

    /// <summary>Creates the hosted search scaffold with caller-owned dependencies.</summary>
    public BetterSearchService(
        HttpClient httpClient,
        IClientAPIKeyService clientAPIKeyService,
        ILogger<BetterSearchService> logger)
    {
        _httpClient = httpClient;
        _clientAPIKeyService = clientAPIKeyService;
        _logger = logger;
    }

    /// <summary>
    /// Sends the placeholder request and reports only its HTTP status, not search results.
    /// Transport failures and cancellation propagate to the caller.
    /// </summary>
    public async Task<SearchResults> SearchAsync(string search, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(search);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, SearchUrl);
        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Hosted search returned HTTP {StatusCode}", (int)response.StatusCode);
            return new SearchResults { Success = false };
        }

        // TODO: send the query and API key, then map the hosted search response.
        return new SearchResults { Success = true };
    }
}

/// <summary>Placeholder HTTP outcome; search result items are not implemented yet.</summary>
public class SearchResults
{
    /// <summary>Whether the server returned a successful HTTP status.</summary>
    public bool Success { get; set; }
}

/// <summary>Supplies the API key for the future authenticated search request.</summary>
public interface IClientAPIKeyService
{
    /// <summary>Returns the configured API key.</summary>
    string GetApiKey();
}
