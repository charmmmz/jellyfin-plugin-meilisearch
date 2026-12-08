using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Meilisearch;

internal sealed class TmdbTitleWorker(TmdbTitleCatalog catalog, Indexer indexer, ILogger<TmdbTitleWorker> logger)
    : BackgroundService
{
    private static readonly TimeSpan LookupRetry = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IndexRetry = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(200);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(catalog.Token))
        {
            return;
        }

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        while (!stoppingToken.IsCancellationRequested)
        {
            var key = await catalog.NextAsync(stoppingToken).ConfigureAwait(false);
            string[]? titles;
            try
            {
                titles = await FetchAsync(client, catalog.Token, key, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested
                && exception is HttpRequestException or OperationCanceledException or IOException
                    or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                var status = (exception as HttpRequestException)?.StatusCode;
                var waitForService = status is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                catalog.Retry(key, LookupRetry);
                logger.LogWarning("TMDB title lookup deferred for {Media}/{TmdbId} ({Error})",
                    key.Media, key.Id, status?.ToString() ?? exception.GetType().Name);
                await Task.Delay(waitForService ? LookupRetry : RequestInterval, stoppingToken).ConfigureAwait(false);
                continue;
            }

            var ids = catalog.Complete(key, titles);
            await WriteTitlesAsync(ids, stoppingToken).ConfigureAwait(false);
            await Task.Delay(RequestInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task WriteTitlesAsync(Guid[] ids, CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await indexer.UpdateSearchTitles(ids).WaitAsync(stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Meilisearch could not write TMDB titles for {Count} items ({Error}), retrying",
                    ids.Length, exception.GetType().Name);
                await Task.Delay(IndexRetry, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<string[]?> FetchAsync(
        HttpClient client, string token, TmdbTitleKey key, CancellationToken cancellationToken)
    {
        var id = key.Id.ToString(CultureInfo.InvariantCulture);
        var url = new UriBuilder($"https://api.themoviedb.org/3/{key.Media}/{id}")
        {
            Query = "language=en-US&append_to_response=translations,alternative_titles"
        };
        var isApiKey = token.Length == 32 && token.All(Uri.IsHexDigit);
        if (isApiKey)
        {
            url.Query += "&api_key=" + token;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url.Uri);
        if (!isApiKey)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ReadTitles(document.RootElement, key);
    }

    internal static string[] ReadTitles(JsonElement item, TmdbTitleKey key)
    {
        if (item.GetProperty("id").GetInt32() != key.Id)
        {
            throw new JsonException("TMDB title response has a different item ID");
        }

        var isSeries = key.Media == "tv";
        var field = isSeries ? "name" : "title";
        var titles = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(JsonElement element, string property)
        {
            if (element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var title = string.Join(' ', value.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (title.Length > 0 && seen.Add(title.Normalize(NormalizationForm.FormKC)))
                {
                    titles.Add(title);
                }
            }
        }

        Add(item, "original_" + field);
        Add(item, field);
        foreach (var translation in item.GetProperty("translations").GetProperty("translations").EnumerateArray())
        {
            if (translation.GetProperty("iso_639_1").GetString() is "en" or "zh")
            {
                Add(translation.GetProperty("data"), field);
            }
        }

        var alternatives = item.GetProperty("alternative_titles").GetProperty(isSeries ? "results" : "titles");
        foreach (var alternative in alternatives.EnumerateArray())
        {
            if (alternative.GetProperty("iso_3166_1").GetString() is
                "CN" or "TW" or "HK" or "MO" or "SG" or "US" or "GB" or "CA" or "AU" or "NZ" or "IE")
            {
                Add(alternative, "title");
            }
        }

        return [.. titles];
    }
}
