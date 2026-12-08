using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Meilisearch;

/// <summary>Shares cached titles and pending lookups between the indexer and the background worker.</summary>
public sealed class TmdbTitleCatalog
{
    private static readonly TimeSpan TitleLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan MissingTitleLifetime = TimeSpan.FromDays(7);
    private static readonly string MovieType = typeof(Movie).FullName!;
    private static readonly string SeriesType = typeof(Series).FullName!;

    private readonly object _sync = new();
    private readonly Dictionary<string, TmdbTitleRecord> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<TmdbTitleKey, PendingLookup> _pending = new();
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(1);
    private readonly ILogger<TmdbTitleCatalog> _logger;
    private readonly string _cachePath;

    public TmdbTitleCatalog(IApplicationPaths paths, ILogger<TmdbTitleCatalog> logger)
        : this(
            Path.Combine(paths.PluginConfigurationsPath, "meilisearch-tmdb-titles.json"),
            Environment.GetEnvironmentVariable("JELLYFIN_MEILI_TMDB_TOKEN_FILE"),
            Environment.GetEnvironmentVariable("JELLYFIN_MEILI_TMDB_TITLE_CACHE_SEED"),
            logger)
    {
    }

    internal TmdbTitleCatalog(string cachePath, string? tokenPath, string? seedPath, ILogger<TmdbTitleCatalog> logger)
    {
        _logger = logger;
        _cachePath = cachePath;
        if (string.IsNullOrWhiteSpace(tokenPath))
        {
            return;
        }

        try
        {
            Token = File.ReadAllText(tokenPath).Trim();
            if (Token.Length == 0)
            {
                logger.LogWarning("The Meilisearch TMDB token file is empty");
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The Meilisearch TMDB token file could not be read ({Error})", exception.GetType().Name);
            return;
        }

        // Prefer this plugin's cache. The existing Python cache uses the same record format.
        if (!TryLoadCache(cachePath) && !string.IsNullOrWhiteSpace(seedPath) && TryLoadCache(seedPath))
        {
            SaveCache();
        }
    }

    internal string? Token { get; }

    internal MeilisearchItem Apply(MeilisearchItem item)
    {
        if (string.IsNullOrEmpty(Token) || !Guid.TryParse(item.Guid, out var itemId)
            || !int.TryParse(item.TmdbId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return item;
        }

        var media = item.Type == MovieType ? "movie" : item.Type == SeriesType ? "tv" : null;
        if (media is null)
        {
            return item;
        }

        var key = new TmdbTitleKey(media, id);
        TmdbTitleRecord? record;
        lock (_sync)
        {
            _cache.TryGetValue(key.CacheKey, out record);
            if (record is null || !IsFresh(record))
            {
                if (!_pending.TryGetValue(key, out var pending))
                {
                    pending = new PendingLookup();
                    _pending.Add(key, pending);
                    _changed.Writer.TryWrite(true);
                }

                pending.Items.Add(itemId);
            }
        }

        return item with { LocalizedSearchTitles = record?.Titles };
    }

    internal async Task<TmdbTitleKey> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTimeOffset? next = null;
            var now = DateTimeOffset.UtcNow;
            lock (_sync)
            {
                foreach (var (key, pending) in _pending)
                {
                    if (pending.NextAttempt <= now)
                    {
                        return key;
                    }

                    if (next is null || pending.NextAttempt < next)
                    {
                        next = pending.NextAttempt;
                    }
                }
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (next is not null)
            {
                var delay = next.Value - DateTimeOffset.UtcNow;
                wait.CancelAfter(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
            }

            try
            {
                await _changed.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A lookup became eligible for retry.
            }
        }
    }

    internal void Retry(TmdbTitleKey key, TimeSpan delay)
    {
        lock (_sync)
        {
            _pending[key].NextAttempt = DateTimeOffset.UtcNow + delay;
        }
    }

    internal Guid[] Complete(TmdbTitleKey key, string[]? titles)
    {
        Guid[] affected;
        lock (_sync)
        {
            _cache[key.CacheKey] = new TmdbTitleRecord(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), titles);
            affected = [.. _pending[key].Items];
            _pending.Remove(key);
        }

        SaveCache();
        return affected;
    }

    private static bool IsFresh(TmdbTitleRecord record)
    {
        var lifetime = record.Titles is { Length: > 0 } ? TitleLifetime : MissingTitleLifetime;
        return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - record.Fetched < lifetime.TotalSeconds;
    }

    private bool TryLoadCache(string path)
    {
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, TmdbTitleRecord?>>(File.ReadAllText(path));
            if (data is null)
            {
                return false;
            }

            foreach (var (key, record) in data)
            {
                if (record is not null && record.Fetched > 0
                    && record.Fetched <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                {
                    _cache[key] = record;
                }
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The Meilisearch TMDB title cache could not be read ({Error})", exception.GetType().Name);
            return false;
        }
    }

    private void SaveCache()
    {
        try
        {
            var temporary = _cachePath + ".pending";
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            // The background worker is the only writer. Indexing threads only read the cache.
            File.WriteAllText(temporary, JsonSerializer.Serialize(_cache));
            File.Move(temporary, _cachePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The Meilisearch TMDB title cache could not be saved ({Error})", exception.GetType().Name);
        }
    }

    private sealed class PendingLookup
    {
        public HashSet<Guid> Items { get; } = [];
        public DateTimeOffset NextAttempt { get; set; }
    }
}

internal readonly record struct TmdbTitleKey(string Media, int Id)
{
    internal string CacheKey => Media == "movie"
        ? Id.ToString(CultureInfo.InvariantCulture)
        : "tv:" + Id.ToString(CultureInfo.InvariantCulture);
}

internal sealed record TmdbTitleRecord(
    [property: JsonPropertyName("fetched")] long Fetched,
    [property: JsonPropertyName("titles")] string[]? Titles);
