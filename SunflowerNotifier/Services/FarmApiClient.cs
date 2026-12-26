
using System.Net.Http.Json;
using System.Text.Json;
using SunflowerNotifier.Models;

namespace SunflowerNotifier.Services;

public class FarmApiClient
{
    private readonly HttpClient _httpClient;

    public FarmApiClient(
        HttpClient httpClient,
        IConfiguration configuration)
    {
        _httpClient = httpClient;

        var apiKey = configuration["SunflowerApi:ApiKey"];

        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException(
                "Sunflower API key is missing.");

        _httpClient.DefaultRequestHeaders.Add(
            "x-api-key", apiKey);
    }


    public async Task<FarmSnapshot> GetFarmAsync(
        string farmId,
        CancellationToken cancellationToken)
    {
        var url =
            $"https://api.sunflower-land.com/community/farms/{Uri.EscapeDataString(farmId)}";

        using var response = await _httpClient.GetAsync(
            url,
            cancellationToken
        );

        if ((int)response.StatusCode == 429)
        {
            TimeSpan? retryAfter = null;

            var retryHeader = response.Headers.RetryAfter;

            if (retryHeader?.Delta is not null)
            {
                retryAfter = retryHeader.Delta;
            }
            else if (retryHeader?.Date is not null)
            {
                retryAfter = retryHeader.Date.Value - DateTimeOffset.UtcNow;
            }

            throw new SunflowerApiRateLimitException(retryAfter);
        }

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);

        using var document = await System.Text.Json.JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken
        );

        var root = document.RootElement;

        var updatedAt = root.GetProperty("updatedAt").ToString();

        var farm = root.TryGetProperty("farm", out var farmElement)
            ? farmElement.Clone()
            : root.Clone();

        return new FarmSnapshot(updatedAt, farm);
    }

}