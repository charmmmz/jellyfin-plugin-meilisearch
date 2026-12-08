using System.Globalization;
using System.Net;
using System.Text.Json;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Meilisearch.Tests;

public sealed class TmdbTitleTests
{
    [Fact]
    public async Task FetchReadsRegionalTitlesAndKeepsOneCopy()
    {
        using var client = new HttpClient(new StubHandler(HttpStatusCode.OK, """
        {
          "id": 207784,
          "original_name": "ダンジョン飯",
          "name": "Delicious in Dungeon",
          "translations": {"translations": [
            {"iso_639_1": "en", "data": {"name": "delicious  in dungeon"}},
            {"iso_639_1": "zh", "data": {"name": "迷宫饭"}},
            {"iso_639_1": "fr", "data": {"name": "Gloutons et Dragons"}}
          ]},
          "alternative_titles": {"results": [
            {"iso_3166_1": "TW", "title": "迷宮飯"},
            {"iso_3166_1": "JP", "title": "Other Japanese Title"}
          ]}
        }
        """));

        var titles = await TmdbTitleWorker.FetchAsync(client, "test-token", new TmdbTitleKey("tv", 207784),
            TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "ダンジョン飯", "Delicious in Dungeon", "迷宫饭", "迷宮飯" }, titles);
    }

    [Fact]
    public async Task LookupHandlesUnavailableAndMissingTitlesSeparately()
    {
        var key = new TmdbTitleKey("movie", 550);
        using var missing = new HttpClient(new StubHandler(HttpStatusCode.NotFound, "{}"));
        using var busy = new HttpClient(new StubHandler(HttpStatusCode.TooManyRequests, "{}"));
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.Null(await TmdbTitleWorker.FetchAsync(missing, "test-token", key, cancellationToken));
        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => TmdbTitleWorker.FetchAsync(busy, "test-token", key, cancellationToken));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
    }

    [Fact]
    public async Task ReusesSeedAndIncludesFetchedTitlesOnLaterIndexing()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var tokenPath = Path.Combine(directory.FullName, "token");
            var seedPath = Path.Combine(directory.FullName, "titles.json");
            var cachePath = Path.Combine(directory.FullName, "plugin-cache.json");
            var cancellationToken = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(tokenPath, "test-token", cancellationToken);
            await File.WriteAllTextAsync(seedPath, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["550"] = new { fetched = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), titles = new[] { "搏击俱乐部" } }
            }), cancellationToken);

            var catalog = new TmdbTitleCatalog(cachePath, tokenPath, seedPath, NullLogger<TmdbTitleCatalog>.Instance);
            var movie = CreateItem(typeof(Movie).FullName!, 550);
            var series = CreateItem(typeof(Series).FullName!, 550);
            var seriesVersion = CreateItem(typeof(Series).FullName!, 550);
            Assert.Equal(new[] { "搏击俱乐部" }, catalog.Apply(movie).LocalizedSearchTitles);
            Assert.Null(catalog.Apply(series).LocalizedSearchTitles);
            Assert.Null(catalog.Apply(seriesVersion).LocalizedSearchTitles);

            var key = await catalog.NextAsync(cancellationToken);
            Assert.Equal(new TmdbTitleKey("tv", 550), key);
            var updated = catalog.Complete(key, ["劇集別名"]);
            Assert.Equal(new[] { Guid.Parse(series.Guid), Guid.Parse(seriesVersion.Guid) }.Order(), updated.Order());
            Assert.Equal(new[] { "劇集別名" }, catalog.Apply(series).LocalizedSearchTitles);

            // A restart or a full reindex can use the native cache without the original seed.
            var reloaded = new TmdbTitleCatalog(cachePath, tokenPath, null, NullLogger<TmdbTitleCatalog>.Instance);
            Assert.Equal(new[] { "搏击俱乐部" }, reloaded.Apply(movie).LocalizedSearchTitles);
            Assert.Equal(new[] { "劇集別名" }, reloaded.Apply(series).LocalizedSearchTitles);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("迷宫饭", "all")]
    [InlineData("哈利·波特", "all")]
    [InlineData("Harry Potter", "last")]
    [InlineData("ダンジョン飯", "last")]
    public void ChineseTitlesMatchEveryTerm(string query, string expected)
    {
        Assert.Equal(expected, MeilisearchSearchProvider.ResolveMatchingStrategy(query, "last"));
    }

    private static MeilisearchItem CreateItem(string type, int tmdbId) => new(
        Guid.NewGuid().ToString(), type, ParentId: null, Name: "Test item", Overview: null, OriginalTitle: null,
        SeriesName: null, ProductionYear: null, Artists: null, AlbumArtists: null, Genres: null, Studios: null,
        Tags: null, IsFolder: null, CommunityRating: null, CriticRating: null, Path: null, Tagline: null,
        SortName: null, MediaType: null, AncestorIds: null, TmdbId: tmdbId.ToString(CultureInfo.InvariantCulture));

    private sealed class StubHandler(HttpStatusCode status, string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("api.themoviedb.org", request.RequestUri?.Host);
            Assert.Contains("translations,alternative_titles", request.RequestUri?.Query);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(payload) });
        }
    }
}
