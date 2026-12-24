using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PStream.Catalog;
using Jellyfin.Plugin.P2PStream.Providers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PStream.Virtual;

/// <summary>
/// Streams search without polluting the library: TMDB results (and their posters/details/seasons/episodes) are served
/// as virtual items. Only when Play is pressed is the real .strm item created in the search library (so Jellyfin's
/// normal playback, history and Continue Watching work); titles nobody has watched for N days are removed by cleanup.
/// </summary>
public sealed partial class VirtualSearchService
{
    private const int MinVotes = 10;
    private const int MaxMovies = 10;
    private const int MaxShows = 5;
    private static readonly TimeSpan SearchCacheAge = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PageBudget = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan ExistingCacheAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ImageCacheAge = TimeSpan.FromHours(12);

    private readonly TmdbClient _tmdb;
    private readonly StreamOptions _options;
    private readonly StreamResolver _resolver;
    private readonly StreamUrlBuilder _urls;
    private readonly CatalogBuilder _catalog;
    private readonly LibrarySetup _libraries;
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providers;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;
    private readonly IApplicationPaths _paths;
    private string? _serverId;
    private readonly Dictionary<Guid, HashSet<Guid>> _favorites;
    private readonly object _favoritesLock = new();
    private readonly ILogger<VirtualSearchService> _logger;

    private readonly ConcurrentDictionary<string, SearchCacheEntry> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, ImagePaths> _imagePaths = new();
    private readonly ConcurrentDictionary<string, Task> _fills = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, VirtualImport> _imports;
    private readonly object _importsSaveLock = new();
    private (HashSet<int> Movies, HashSet<int> Shows, DateTime At) _existing = ([], [], DateTime.MinValue);

    public VirtualSearchService(
        TmdbClient tmdb,
        StreamOptions options,
        StreamResolver resolver,
        StreamUrlBuilder urls,
        CatalogBuilder catalog,
        LibrarySetup libraries,
        ILibraryManager libraryManager,
        IProviderManager providers,
        IUserManager users,
        IUserDataManager userData,
        IApplicationPaths paths,
        ILogger<VirtualSearchService> logger)
    {
        _tmdb = tmdb;
        _options = options;
        _resolver = resolver;
        _urls = urls;
        _catalog = catalog;
        _libraries = libraries;
        _libraryManager = libraryManager;
        _providers = providers;
        _users = users;
        _userData = userData;
        _paths = paths;
        _logger = logger;
        _imports = LoadImports();
        _favorites = LoadFavorites();
    }

    private sealed record SearchCacheEntry(DateTime At, List<TmdbSearchResult> Results);

    private sealed record ImagePaths(string? Poster, string? Backdrop, string? Still, DateTime At);

    private sealed record VirtualImport(Guid RealId, string Dir, DateTime At);

    private sealed record PosterPaths(string? Poster, string? Backdrop);

    private bool Enabled => Plugin.Instance?.Configuration.SearchIntegration != false && _tmdb.IsConfigured;

    // ------------------------------------------------------------------ search

    public async Task<List<TmdbSearchResult>> SearchAsync(string term, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(term))
        {
            return [];
        }

        var key = term.Trim().ToLowerInvariant();
        if (_searchCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < SearchCacheAge)
        {
            return hit.Results;
        }

        var query = term.Trim();
        var raw = await _tmdb.SearchRichAsync(query, ct).ConfigureAwait(false);
        var good = GoodResults(raw);
        if (good.Count == 0)
        {
            // Russian queries typed in a different case ending ("Дневники вампиров" vs "Дневники вампира") find nothing
            // on TMDB; retry with the last word shortened to its stem before giving up.
            foreach (var fallback in FallbackQueries(query))
            {
                var retry = await _tmdb.SearchRichAsync(fallback, ct).ConfigureAwait(false);
                good = GoodResults(retry);
                if (good.Count > 0)
                {
                    break;
                }
            }
        }

        // Virtual results are de-duplicated against the real items in this same search answer (see the filter), not
        // hidden just because the title was imported earlier: Jellyfin's own search may miss an imported title for a
        // differently inflected query ("Дневники вампиров" vs "Дневники вампира").
        var movies = good.Where(r => r.IsMovie).Take(MaxMovies).ToList();
        var shows = good.Where(r => !r.IsMovie).Take(MaxShows).ToList();
        var result = movies.Concat(shows).ToList();
        _searchCache[key] = new SearchCacheEntry(DateTime.UtcNow, result);
        _logger.LogInformation("Virtual search {Term}: {Movies} movies, {Shows} shows", term, movies.Count, shows.Count);
        return result;
    }

    // TMDB's own order can push a franchise's later films (e.g. Deathly Hallows) below minor spin-offs; the most
    // voted titles are the ones people searching for the franchise mean.
    private static List<TmdbSearchResult> GoodResults(IEnumerable<TmdbSearchResult> raw) =>
        raw.Where(r => r.VoteCount >= MinVotes)
            .OrderByDescending(r => r.VoteCount)
            .ThenByDescending(r => r.VoteAverage ?? 0)
            .ToList();

    private static IEnumerable<string> FallbackQueries(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            yield break;
        }

        var last = words[^1];
        for (var cut = 1; cut <= 3 && last.Length - cut >= 3; cut++)
        {
            var candidate = string.Join(' ', words[..^1].Append(last[..^cut]));
            if (candidate.Length >= 2 && !string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase))
            {
                yield return candidate;
            }
        }
    }

    public BaseItemDto ToSearchDto(TmdbSearchResult r, Guid? userId = null)
    {
        var reference = new VirtualRef(r.IsMovie ? VirtualKind.Movie : VirtualKind.Series, r.Id);
        RememberPaths(reference, r.PosterPath, r.BackdropPath, null);
        var dto = NewDto(reference, r.Title, r.OriginalTitle, r.Overview, r.Year, r.VoteAverage, r.IsMovie ? BaseItemKind.Movie : BaseItemKind.Series, userId);
        if (r.IsMovie)
        {
            dto.IsMovie = true;
            dto.IsSeries = false;
        }
        else
        {
            dto.IsSeries = true;
            dto.IsMovie = false;
            dto.IsFolder = true;
        }

        ApplyImages(dto, reference, r.PosterPath, r.BackdropPath);
        return dto;
    }

    public SearchHint ToSearchHint(TmdbSearchResult r)
    {
        var reference = new VirtualRef(r.IsMovie ? VirtualKind.Movie : VirtualKind.Series, r.Id);
        RememberPaths(reference, r.PosterPath, r.BackdropPath, null);
        var hint = new SearchHint
        {
            Id = reference.ToGuid(),
            ItemId = reference.ToGuid(),
            Name = r.Title,
            MatchedTerm = r.Title,
            ProductionYear = r.Year,
            Type = r.IsMovie ? BaseItemKind.Movie : BaseItemKind.Series,
            IsFolder = !r.IsMovie,
            MediaType = MediaType.Video,
            PrimaryImageTag = r.PosterPath is null ? null : Tag(r.PosterPath),
            PrimaryImageAspectRatio = r.PosterPath is null ? null : 0.6666666666666666,
            BackdropImageTag = r.BackdropPath is null ? null : Tag(r.BackdropPath),
            BackdropImageItemId = r.BackdropPath is null ? null : reference.ToGuid().ToString("N"),
            EpisodeCount = null
        };
        return hint;
    }

    // ------------------------------------------------------------------ details

    public async Task<BaseItemDto?> GetItemAsync(VirtualRef r, CancellationToken ct, Guid? userId = null)
    {
        switch (r.Kind)
        {
            case VirtualKind.Movie:
                return await MovieDtoAsync(r, ct, userId).ConfigureAwait(false);
            case VirtualKind.Series:
                return await SeriesDtoAsync(r, ct, userId).ConfigureAwait(false);
            case VirtualKind.Season:
                return await SeasonDtoAsync(r, ct, userId).ConfigureAwait(false);
            case VirtualKind.Episode:
                return await EpisodeDtoAsync(r, ct, userId).ConfigureAwait(false);
            default:
                return null;
        }
    }

    private async Task<BaseItemDto> MovieDtoAsync(VirtualRef r, CancellationToken ct, Guid? userId)
    {
        var j = await _tmdb.GetMovieDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var title = Text(j, "title") ?? Text(j, "original_title") ?? "Movie";
        var poster = Text(j, "poster_path");
        var backdrop = Text(j, "backdrop_path");
        RememberPaths(r, poster, backdrop, null);
        var dto = NewDto(r, title, Text(j, "original_title"), Text(j, "overview"), Year(Text(j, "release_date")), Double(j, "vote_average"), BaseItemKind.Movie, userId);
        dto.IsMovie = true;
        dto.IsSeries = false;
        dto.PremiereDate = ParseDate(Text(j, "release_date"));
        dto.RunTimeTicks = RuntimeTicks(Int(j, "runtime"));
        dto.Taglines = Strings(j["taglines"]);
        dto.Status = Text(j, "status");
        dto.Genres = JsonArrayNames(j["genres"]);
        dto.ProductionLocations = JsonArrayNames(j["production_countries"], "name");
        dto.OfficialRating = null;
        var imdb = Text(j, "imdb_id");
        if (!string.IsNullOrEmpty(imdb))
        {
            dto.ProviderIds = new Dictionary<string, string>(dto.ProviderIds) { ["Imdb"] = imdb };
        }

        ApplyImages(dto, r, poster, backdrop);
        var sources = await GetSourcesAsync(r, r.ToGuid(), null, redact: true, ct).ConfigureAwait(false);
        dto.MediaSources = sources;
        dto.MediaSourceCount = sources.Length;
        dto.MediaStreams = sources.FirstOrDefault()?.MediaStreams?.ToArray();
        return dto;
    }

    private async Task<BaseItemDto> SeriesDtoAsync(VirtualRef r, CancellationToken ct, Guid? userId)
    {
        var j = await _tmdb.GetShowDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var title = Text(j, "name") ?? Text(j, "original_name") ?? "Show";
        var poster = Text(j, "poster_path");
        var backdrop = Text(j, "backdrop_path");
        RememberPaths(r, poster, backdrop, null);
        var dto = NewDto(r, title, Text(j, "original_name"), Text(j, "overview"), Year(Text(j, "first_air_date")), Double(j, "vote_average"), BaseItemKind.Series, userId);
        dto.IsSeries = true;
        dto.IsMovie = false;
        dto.IsFolder = true;
        dto.PremiereDate = ParseDate(Text(j, "first_air_date"));
        dto.EndDate = ParseDate(Text(j, "last_air_date"));
        dto.Status = Text(j, "status");
        dto.RunTimeTicks = RuntimeTicks((Int(j, "episode_run_time") is int er && er > 0) ? er : null);
        if (j["episode_run_time"] is JsonArray runtimes && runtimes.Count > 0 && (int?)runtimes[0] is int rt && rt > 0)
        {
            dto.RunTimeTicks = RuntimeTicks(rt);
        }

        dto.Genres = JsonArrayNames(j["genres"]);
        dto.ProductionLocations = JsonArrayNames(j["production_countries"], "name");
        dto.ChildCount = Int(j, "number_of_seasons");
        dto.RecursiveItemCount = Int(j, "number_of_episodes");
        var imdb = Text(j["external_ids"], "imdb_id") ?? Text(j, "imdb_id");
        var tvdb = Int(j["external_ids"], "tvdb_id");
        var ids = new Dictionary<string, string>(dto.ProviderIds);
        if (!string.IsNullOrEmpty(imdb))
        {
            ids["Imdb"] = imdb;
        }

        if (tvdb is int tv && tv > 0)
        {
            ids["Tvdb"] = tv.ToString(CultureInfo.InvariantCulture);
        }

        dto.ProviderIds = ids;
        ApplyImages(dto, r, poster, backdrop);

        // Opening a show starts loading its first regular episode, so Play on the show page doesn't wait for the torrent.
        var firstSeason = (j["seasons"] as JsonArray ?? [])
            .Select(s => (int?)s?["season_number"] ?? 0)
            .Where(n => n > 0)
            .DefaultIfEmpty(0)
            .Min();
        if (firstSeason > 0)
        {
            Prewarm(new VirtualRef(VirtualKind.Episode, r.TmdbId, firstSeason, 1));
        }

        // Series/Season pages don't have playable sources: leave MediaSources null (an empty array makes Jellyfin
        // Web's track selector read a[0].Id of an empty list).
        return dto;
    }

    private async Task<BaseItemDto?> SeasonDtoAsync(VirtualRef r, CancellationToken ct, Guid? userId)
    {
        var show = await _tmdb.GetShowDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var seasonNode = (show["seasons"] as JsonArray ?? [])
            .FirstOrDefault(s => (int?)s?["season_number"] == r.Season);
        var poster = Text(seasonNode, "poster_path") ?? Text(show, "poster_path");
        var backdrop = Text(show, "backdrop_path");
        RememberPaths(r, poster, backdrop, null);
        var name = Text(seasonNode, "name") ?? (r.Season == 0 ? "Specials" : "Season " + r.Season.ToString(CultureInfo.InvariantCulture));
        var dto = NewDto(r, name, null, Text(seasonNode, "overview"), Year(Text(seasonNode, "air_date")), null, BaseItemKind.Season, userId);
        dto.IndexNumber = r.Season;
        dto.ParentIndexNumber = null;
        dto.SeriesId = new VirtualRef(VirtualKind.Series, r.TmdbId).ToGuid();
        dto.ParentId = dto.SeriesId;
        dto.SeriesName = Text(show, "name");
        dto.SeasonName = name;
        dto.IsFolder = true;
        dto.ChildCount = Int(seasonNode, "episode_count");
        dto.PremiereDate = ParseDate(Text(seasonNode, "air_date"));
        ApplyImages(dto, r, poster, backdrop);
        return dto;
    }

    private async Task<BaseItemDto?> EpisodeDtoAsync(VirtualRef r, CancellationToken ct, Guid? userId)
    {
        var season = await _tmdb.GetSeasonDetailsAsync(r.TmdbId, r.Season, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var show = await _tmdb.GetShowDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var epNode = (season["episodes"] as JsonArray ?? [])
            .FirstOrDefault(e => (int?)e?["episode_number"] == r.Episode);
        if (epNode is null)
        {
            return null;
        }

        var still = Text(epNode, "still_path");
        var poster = Text(show, "poster_path");
        var backdrop = Text(show, "backdrop_path");
        RememberPaths(r, still ?? poster, backdrop, still);
        var title = Text(show, "name") ?? Text(season, "name") ?? "Show";
        var epName = Text(epNode, "name") ?? $"Episode {r.Episode}";
        var seasonName = Text(season, "name") ?? "Season " + r.Season.ToString(CultureInfo.InvariantCulture);
        var dto = NewDto(r, epName, null, Text(epNode, "overview"), Year(Text(epNode, "air_date")), Double(epNode, "vote_average"), BaseItemKind.Episode, userId);
        dto.IndexNumber = r.Episode;
        dto.ParentIndexNumber = r.Season;
        dto.SeriesId = new VirtualRef(VirtualKind.Series, r.TmdbId).ToGuid();
        dto.SeasonId = new VirtualRef(VirtualKind.Season, r.TmdbId, r.Season).ToGuid();
        dto.SeriesName = title;
        dto.SeasonName = seasonName;
        dto.EpisodeTitle = epName;
        dto.IsFolder = false;
        dto.PremiereDate = ParseDate(Text(epNode, "air_date"));
        dto.RunTimeTicks = RuntimeTicks(Int(epNode, "runtime"));
        ApplyImages(dto, r, still ?? poster, backdrop);
        // Episode cards use the still as Primary; image endpoint maps Primary to still when one was remembered.
        var sources = await GetSourcesAsync(r, r.ToGuid(), null, redact: true, ct).ConfigureAwait(false);
        dto.MediaSources = sources;
        dto.MediaSourceCount = sources.Length;
        dto.MediaStreams = sources.FirstOrDefault()?.MediaStreams?.ToArray();
        return dto;
    }

    public async Task<List<BaseItemDto>> GetSeasonsAsync(int tmdbId, CancellationToken ct, Guid? userId = null)
    {
        var show = await _tmdb.GetShowDetailsAsync(tmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var result = new List<BaseItemDto>();
        var seriesGuid = new VirtualRef(VirtualKind.Series, tmdbId).ToGuid();
        var showName = Text(show, "name") ?? "Show";
        foreach (var s in (show["seasons"] as JsonArray ?? []).Where(s => (int?)s?["season_number"] is int n && n > 0))
        {
            var num = (int?)s!["season_number"] ?? 1;
            var reference = new VirtualRef(VirtualKind.Season, tmdbId, num);
            var name = Text(s, "name") ?? "Season " + num.ToString(CultureInfo.InvariantCulture);
            var poster = Text(s, "poster_path") ?? Text(show, "poster_path");
            RememberPaths(reference, poster, Text(show, "backdrop_path"), null);
            var dto = NewDto(reference, name, null, Text(s, "overview"), Year(Text(s, "air_date")), null, BaseItemKind.Season, userId);
            dto.IndexNumber = num;
            dto.SeriesId = seriesGuid;
            dto.ParentId = seriesGuid;
            dto.SeriesName = showName;
            dto.SeasonName = name;
            dto.IsFolder = true;
            dto.ChildCount = Int(s, "episode_count");
            dto.PremiereDate = ParseDate(Text(s, "air_date"));
            ApplyImages(dto, reference, poster, Text(show, "backdrop_path"));
            result.Add(dto);
        }

        return result;
    }

    public async Task<List<BaseItemDto>> GetEpisodesAsync(int tmdbId, int? seasonNumber, CancellationToken ct, Guid? userId = null)
    {
        var show = await _tmdb.GetShowDetailsAsync(tmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var showName = Text(show, "name") ?? "Show";
        var showPoster = Text(show, "poster_path");
        var showBackdrop = Text(show, "backdrop_path");
        // Season 0 is TMDB's "Specials": don't list it among the show's normal episodes (the TV app's Play button
        // takes the first episode from this list, and S00E01 has no torrents).
        var seasons = seasonNumber is int requestedSeason
            ? [requestedSeason]
            : (show["seasons"] as JsonArray ?? [])
                .Select(s => (int?)s?["season_number"] ?? -1)
                .Where(n => n > 0)
                .OrderBy(n => n)
                .ToList();
        var result = new List<BaseItemDto>();
        var seriesGuid = new VirtualRef(VirtualKind.Series, tmdbId).ToGuid();
        foreach (var seasonNum in seasons)
        {
            var season = await _tmdb.GetSeasonDetailsAsync(tmdbId, seasonNum, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
            var seasonName = Text(season, "name") ?? "Season " + seasonNum.ToString(CultureInfo.InvariantCulture);
            var seasonGuid = new VirtualRef(VirtualKind.Season, tmdbId, seasonNum).ToGuid();
            foreach (var e in season["episodes"] as JsonArray ?? [])
            {
                var epNum = (int?)e?["episode_number"] ?? 0;
                if (epNum <= 0)
                {
                    continue;
                }

                var reference = new VirtualRef(VirtualKind.Episode, tmdbId, seasonNum, epNum);
                var still = Text(e, "still_path");
                RememberPaths(reference, still ?? showPoster, showBackdrop, still);
                var epName = Text(e, "name") ?? $"Episode {epNum}";
                var dto = NewDto(reference, epName, null, Text(e, "overview"), Year(Text(e, "air_date")), Double(e, "vote_average"), BaseItemKind.Episode, userId);
                dto.IndexNumber = epNum;
                dto.ParentIndexNumber = seasonNum;
                dto.SeriesId = seriesGuid;
                dto.SeasonId = seasonGuid;
                dto.SeriesName = showName;
                dto.SeasonName = seasonName;
                dto.EpisodeTitle = epName;
                dto.IsFolder = false;
                dto.PremiereDate = ParseDate(Text(e, "air_date"));
                dto.RunTimeTicks = RuntimeTicks(Int(e, "runtime"));
                ApplyImages(dto, reference, still ?? showPoster, showBackdrop);
                result.Add(dto);
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ virtual media sources

    public async Task<MediaSourceInfo[]> GetSourcesAsync(VirtualRef r, Guid virtualItemId, HttpRequest? request, bool redact, CancellationToken ct)
    {
        var mediaRequest = r.ToMediaRequest();
        if (mediaRequest is null)
        {
            return [];
        }

        var strmUrl = r.IsMovie ? _urls.Movie(r.TmdbId, request) : _urls.Episode(r.TmdbId, r.Season, r.Episode, request);
        var releases = new List<ReleaseCandidate>();
        Task<List<ReleaseCandidate>>? waiting = null;
        try
        {
            if (_options.TryGetCached(mediaRequest, out var cached))
            {
                releases = cached;
            }
            else
            {
                waiting = _options.GetAsync(mediaRequest, ct);
                releases = await waiting.WaitAsync(PageBudget, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogInformation("Virtual page {Ref}: releases still loading", r);

            // The search carries on in the background: pre-load the release it picks as soon as it has one, so Play
            // pressed right after the page opens doesn't start from scratch.
            if (waiting is not null)
            {
                var requestForWarm = mediaRequest;
                _ = waiting.ContinueWith(
                    t =>
                    {
                        if (t.IsCompletedSuccessfully && t.Result.Count > 0)
                        {
                            try
                            {
                                _resolver.Prewarm(requestForWarm, race: true);
                            }
                            catch (Exception)
                            {
                                // pre-loading is a nicety
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Virtual page {Ref}: could not load releases: {Message}", r, ex.Message);
        }

        // Like a real library title page, start loading the top release as soon as the page is opened, so pressing
        // Play on a virtual card doesn't make the TV app wait for the torrent to start from scratch (and time out).
        if (releases.Count > 0)
        {
            _resolver.Prewarm(mediaRequest, race: true);
        }

        var list = new List<MediaSourceInfo>();
        var auto = new MediaSourceInfo
        {
            Id = virtualItemId.ToString("N"),
            ETag = "auto",
            Name = releases.Count > 0
                ? "Auto (best match) — tries first: " + StreamOptions.MenuLabel(releases[0], seeds: false, type: false)
                : "Auto (best match)",
            Path = strmUrl,
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            SupportsProbing = true,
            MediaStreams = []
        };
        list.Add(auto);

        foreach (var release in releases.Take(Math.Max(1, Plugin.Instance?.Configuration.StreamPickerMax ?? 15)))
        {
            var releaseId = StreamOptions.IdFor(release);
            var versionId = VirtualVersionRegistry.Register(virtualItemId, releaseId);
            var source = new MediaSourceInfo
            {
                Id = versionId.ToString("N"),
                ETag = releaseId,
                Name = StreamOptions.MenuLabel(release),
                Path = strmUrl + "?release=" + releaseId,
                Protocol = MediaProtocol.Http,
                IsRemote = true,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                SupportsProbing = true,
                MediaStreams = []
            };
            if (_options.TryGetProbe(StreamOptions.ProbeKey(mediaRequest, releaseId), out var probe))
            {
                source.MediaStreams = probe.Streams.ToList();
                source.RunTimeTicks = probe.RunTimeTicks;
                source.Bitrate = probe.Bitrate;
                source.DefaultAudioStreamIndex = (probe.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.IsDefault)
                    ?? probe.Streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio))?.Index;
            }

            list.Add(source);
        }

        if (redact)
        {
            foreach (var source in list)
            {
                source.Path = StreamUrlBuilder.Redact(source.Path);
            }
        }

        return list.ToArray();
    }

    public async Task<PlaybackInfoResponse> VirtualPlaybackInfoAsync(VirtualRef r, VirtualRef itemRef, Guid itemId, HttpRequest request, CancellationToken ct)
    {
        var sources = await GetSourcesAsync(itemRef, itemId, request, redact: false, ct).ConfigureAwait(false);
        var info = new PlaybackInfoResponse
        {
            MediaSources = sources,
            PlaySessionId = Guid.NewGuid().ToString("N")
        };
        Jellyfin.Plugin.P2PStream.Api.StreamPickerFilter.UseRequestAddress(request, info);
        return info;
    }

    // ------------------------------------------------------------------ import on Play

    public bool TryMapVirtualToReal(Guid virtualId, out Guid realId)
    {
        if (_imports.TryGetValue(virtualId, out var info))
        {
            realId = info.RealId;
            return true;
        }

        realId = Guid.Empty;
        return false;
    }

    public void TouchVirtual(Guid virtualId)
    {
        if (_imports.TryGetValue(virtualId, out var info))
        {
            _imports[virtualId] = info with { At = DateTime.UtcNow };
            _catalog.MarkSearchImport(info.Dir);
            SaveImports();
        }
    }

    public async Task<(Guid RealId, string Dir)?> EnsurePlayImportAsync(VirtualRef r, Guid requestedId, CancellationToken ct, Guid? userId = null)
    {
        if (_imports.TryGetValue(requestedId, out var known) && _libraryManager.GetItemById(known.RealId) is not null)
        {
            _catalog.MarkSearchImport(known.Dir);
            _imports[requestedId] = known with { At = DateTime.UtcNow };
            SaveImports();
            await TransferFavoriteForAsync(r, requestedId, (known.RealId, known.Dir), userId).ConfigureAwait(false);
            return (known.RealId, known.Dir);
        }

        (Guid RealId, string Dir)? imported;
        switch (r.Kind)
        {
            case VirtualKind.Movie:
                imported = await ImportMovieAsync(r, requestedId, ct).ConfigureAwait(false);
                break;
            case VirtualKind.Episode:
                imported = await ImportEpisodeAsync(r, requestedId, ct).ConfigureAwait(false);
                break;
            case VirtualKind.Series:
            {
                var show = await _tmdb.GetShowAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                var season = show.Seasons.Where(s => s > 0).DefaultIfEmpty(1).Min();
                var episodes = await _tmdb.GetSeasonAsync(r.TmdbId, season, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                var ep = episodes.FirstOrDefault()?.Number ?? 1;
                var epRef = new VirtualRef(VirtualKind.Episode, r.TmdbId, season, ep);
                Prewarm(epRef);
                imported = await ImportEpisodeAsync(epRef, r.ToGuid(), ct).ConfigureAwait(false);
                if (imported is { } ok)
                {
                    RecordImport(requestedId, ok.RealId, ok.Dir);
                    RecordImport(r.ToGuid(), ok.RealId, ok.Dir);
                }

                break;
            }
            default:
                return null;
        }

        if (imported is { } result)
        {
            await TransferFavoriteForAsync(r, requestedId, result, userId).ConfigureAwait(false);
        }

        return imported;
    }

    /// <summary>The real library item that represents an imported title for collections/playlists.</summary>
    public Guid ResolveLibraryItemId(VirtualRef r, (Guid RealId, string Dir) imported)
    {
        if (r.Kind == VirtualKind.Series
            && _libraryManager.FindByPath(imported.Dir, true) is { } found)
        {
            return found.Id;
        }

        return imported.RealId;
    }

    /// <summary>Starts loading a virtual title's release now (e.g. while Play is importing the real item).</summary>
    public void Prewarm(VirtualRef r, string? releaseId = null)
    {
        try
        {
            if (r.ToMediaRequest() is { } mediaRequest)
            {
                _resolver.Prewarm(mediaRequest, releaseId: releaseId, race: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not pre-load {Ref}: {Message}", r, ex.Message);
        }
    }

    // ------------------------------------------------------------------ virtual favorites

    public bool IsFavorite(Guid? userId, Guid itemId)
    {
        if (userId is null)
        {
            return false;
        }

        lock (_favoritesLock)
        {
            return _favorites.TryGetValue(userId.Value, out var set) && set.Contains(itemId);
        }
    }

    public bool SetFavorite(Guid userId, Guid itemId, bool favorite)
    {
        lock (_favoritesLock)
        {
            if (!_favorites.TryGetValue(userId, out var set))
            {
                if (!favorite)
                {
                    return false;
                }

                set = [];
                _favorites[userId] = set;
            }

            var changed = favorite ? set.Add(itemId) : set.Remove(itemId);
            if (changed)
            {
                SaveFavoritesLocked();
            }

            return favorite;
        }
    }

    private Dictionary<Guid, HashSet<Guid>> LoadFavorites()
    {
        try
        {
            if (File.Exists(FavoritesFile)
                && JsonSerializer.Deserialize<Dictionary<Guid, HashSet<Guid>>>(File.ReadAllText(FavoritesFile)) is { } data)
            {
                return data;
            }
        }
        catch (Exception)
        {
            // A broken file only means virtual favorites start empty.
        }

        return [];
    }

    private static string FavoritesFile => Path.Combine(Plugin.Instance!.DataFolderPath, "virtual-favorites.json");

    private void SaveFavoritesLocked()
    {
        try
        {
            var path = FavoritesFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var data = _favorites.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception)
        {
            // Not critical; the in-memory state still works until restart.
        }
    }

    /// <summary>Whether the title already exists in the library (came in through Play or a favorite).</summary>
    public bool IsImported(VirtualRef r)
    {
        var dir = CatalogBuilder.FindExistingAnywhere(r.Kind == VirtualKind.Movie, r.TmdbId);
        if (dir is null)
        {
            return false;
        }

        if (r.Kind == VirtualKind.Movie)
        {
            var file = Directory.EnumerateFiles(dir, "*.strm", SearchOption.TopDirectoryOnly).FirstOrDefault();
            return file is not null && _libraryManager.FindByPath(file, false) is not null;
        }

        return _libraryManager.FindByPath(dir, true) is not null;
    }

    /// <summary>A virtual title favorited before Play becomes a favorite of the real library item imported on Play.</summary>
    private async Task TransferFavoriteForAsync(VirtualRef r, Guid requestedId, (Guid RealId, string Dir) imported, Guid? userId)
    {
        if (userId is null || (!IsFavorite(userId, requestedId) && !IsFavorite(userId, r.ToGuid())))
        {
            return;
        }

        try
        {
            var item = ResolveTitleItem(r, imported.Dir, imported.RealId);
            if (item is not null)
            {
                await PrepareProviderIdsAsync(item, r, CancellationToken.None).ConfigureAwait(false);
                SetRealFavorite(item, userId.Value, true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not transfer favorite for {RealId}: {Message}", imported.RealId, ex.Message);
        }
    }

    /// <summary>
    /// Current user data (favorite, watched state, resume position) of an imported catalog item, read through the
    /// batch path that falls back to the database. Used to correct item pages when Jellyfin's cached item lost its
    /// user data after a metadata refresh (otherwise a page could show stale watched hearts/checkmarks).
    /// </summary>
    public UserItemData? GetRealUserData(Guid userId, Guid itemId)
    {
        try
        {
            var item = _libraryManager.GetItemById(itemId);
            var root = Plugin.Instance?.CatalogPath;
            if (item?.Path is null || string.IsNullOrEmpty(root)
                || !Path.GetFullPath(item.Path).StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var user = _users.GetUserById(userId);
            if (user is null)
            {
                return null;
            }

            var data = _userData.GetUserDataBatch([item], user);
            return data.TryGetValue(itemId, out var found) ? found : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Keeps a real library item's favorite in step when a virtual favorite is removed.</summary>
    public async Task SyncUnfavoriteAsync(VirtualRef r, Guid virtualId, Guid userId)
    {
        try
        {
            var dir = _imports.TryGetValue(virtualId, out var info)
                ? info.Dir
                : CatalogBuilder.FindExistingAnywhere(r.Kind == VirtualKind.Movie, r.TmdbId);
            if (dir is null)
            {
                return;
            }

            BaseItem? item;
            if (r.Kind == VirtualKind.Movie)
            {
                var file = Directory.EnumerateFiles(dir, "*.strm", SearchOption.TopDirectoryOnly).FirstOrDefault();
                var found = file is null ? null : _libraryManager.FindByPath(file, false);
                item = found is null ? null : _libraryManager.GetItemById(found.Id) ?? found;
            }
            else if (r.Kind == VirtualKind.Series)
            {
                item = ResolveTitleItem(r, dir, Guid.Empty);
            }
            else
            {
                item = _imports.TryGetValue(virtualId, out var mapped) ? _libraryManager.GetItemById(mapped.RealId) : null;
            }

            if (item is not null)
            {
                await PrepareProviderIdsAsync(item, r, CancellationToken.None).ConfigureAwait(false);
                SetRealFavorite(item, userId, false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not remove favorite for {VirtualId}: {Message}", virtualId, ex.Message);
        }
    }

    /// <summary>
    /// The library's own item instance: Jellyfin keeps user data on that instance, so saving it through a separate
    /// found-by-path object would leave the library page (which reads the canonical instance) with the old favorite state.
    /// </summary>
    private BaseItem? ResolveTitleItem(VirtualRef r, string dir, Guid realId)
    {
        if (r.Kind == VirtualKind.Series)
        {
            var found = _libraryManager.FindByPath(dir, true);
            return found is null ? _libraryManager.GetItemById(realId) : _libraryManager.GetItemById(found.Id) ?? found;
        }

        return _libraryManager.GetItemById(realId);
    }

    /// <summary>
    /// Jellyfin keys a show's user data (favorites, watched state) by its TVDB id and a movie's by its TMDB id. A freshly
    /// imported item has those provider ids only after its first metadata refresh, so set them before saving user data:
    /// otherwise the favorite lands under a temporary key and the library page doesn't see it.
    /// </summary>
    private async Task PrepareProviderIdsAsync(BaseItem item, VirtualRef r, CancellationToken ct)
    {
        try
        {
            var items = new List<BaseItem> { item };
            if (item is MediaBrowser.Controller.Entities.TV.Episode or MediaBrowser.Controller.Entities.TV.Season
                && item.GetParent() is { } parent)
            {
                items.Add(parent);
            }

            void Set(string key, string? value)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return;
                }

                foreach (var target in items)
                {
                    target.ProviderIds[key] = value.Trim();
                }
            }

            if (r.Kind == VirtualKind.Movie)
            {
                var movie = await _tmdb.GetMovieAsync(r.TmdbId, TmdbClient.SearchLanguage, ct).ConfigureAwait(false);
                Set("Tmdb", r.TmdbId.ToString(CultureInfo.InvariantCulture));
                Set("Imdb", movie.ImdbId);
            }
            else
            {
                var show = await _tmdb.GetShowAsync(r.TmdbId, TmdbClient.SearchLanguage, ct).ConfigureAwait(false);
                Set("Tmdb", r.TmdbId.ToString(CultureInfo.InvariantCulture));
                Set("Tvdb", show.TvdbId);
                Set("Imdb", show.ImdbId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not set provider ids for favorite: {Message}", ex.Message);
        }
    }

    private void SetRealFavorite(BaseItem item, Guid userId, bool favorite)
    {
        var user = _users.GetUserById(userId);
        if (user is null)
        {
            return;
        }

        var data = _userData.GetUserData(user, item);
        if (data is not null && data.IsFavorite != favorite)
        {
            data.IsFavorite = favorite;
            _userData.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserData, CancellationToken.None);
        }
    }

    private async Task<(Guid RealId, string Dir)?> ImportMovieAsync(VirtualRef r, Guid requestedId, CancellationToken ct)
    {
        var info = await _tmdb.GetMovieAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var item = new TmdbItem(info.Id, info.Title, info.Year, true);
        var root = CatalogBuilder.FolderFor(SearchImporter.MovieLibrary);
        var (dir, _) = _catalog.WriteMovie(item, root);
        _catalog.MarkSearchImport(dir);
        await _libraries.ScanIfInLibraryAsync(root, [dir], 0, ct, fast: true).ConfigureAwait(false);
        var file = Directory.EnumerateFiles(dir, "*.strm", SearchOption.TopDirectoryOnly).FirstOrDefault();
        var real = file is null ? null : await WaitForItemByPathAsync(file, false, ct).ConfigureAwait(false);
        if (real is null)
        {
            _logger.LogWarning("Virtual Play: {Title} was written to {Dir} but no library item appeared", info.Title, dir);
            return null;
        }

        RecordImport(requestedId, real.Id, dir);
        RecordImport(r.ToGuid(), real.Id, dir);
        await SeedImagesAsync(dir, real.Id, r, isMovie: true, ct).ConfigureAwait(false);
        _logger.LogInformation("Virtual Play: added movie {Title} to the library ({Id})", info.Title, real.Id);
        return (real.Id, dir);
    }

    private async Task<(Guid RealId, string Dir)?> ImportEpisodeAsync(VirtualRef r, Guid requestedId, CancellationToken ct)
    {
        var show = await _tmdb.GetShowAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
        var item = new TmdbItem(show.Id, show.Name, show.Year, false);
        var root = CatalogBuilder.FolderFor(SearchImporter.ShowLibrary);
        var (dir, file) = _catalog.WriteEpisode(item, root, r.Season, r.Episode);
        _catalog.MarkSearchImport(dir);

        // Don't start metadata refresh yet: the rest of the show is added a moment later, and a refresh running while
        // those files are being scanned would race with the scan (and make Jellyfin delete/duplicate seasons).
        await _libraries.ScanIfInLibraryAsync(root, [dir], 0, ct, fast: true, queueMetadata: false).ConfigureAwait(false);
        var real = await WaitForItemByPathAsync(file, false, ct).ConfigureAwait(false);
        if (real is null)
        {
            _logger.LogWarning("Virtual Play: episode S{Season:00}E{Episode:00} of {Title} was written to {Dir} but no library item appeared", r.Season, r.Episode, show.Name, dir);
            return null;
        }

        RecordImport(requestedId, real.Id, dir);
        RecordImport(r.ToGuid(), real.Id, dir);
        await SeedImagesAsync(dir, real.Id, r, isMovie: false, ct).ConfigureAwait(false);
        _logger.LogInformation("Virtual Play: added {Title} S{Season:00}E{Episode:00} to the library ({Id})", show.Name, r.Season, r.Episode, real.Id);
        _fills.TryAdd(dir, Task.Run(() => FillShowAsync(item, root, dir)));
        return (real.Id, dir);
    }

    private async Task FillShowAsync(TmdbItem show, string root, string dir)
    {
        try
        {
            var (_, written) = await _catalog.WriteShowAsync(show, root, CancellationToken.None).ConfigureAwait(false);
            if (written > 0)
            {
                await _libraries.ScanIfInLibraryAsync(root, [dir], 0, CancellationToken.None, fast: true, queueMetadata: false).ConfigureAwait(false);
                _libraries.QueueMetadataFor([dir]);
                _logger.LogInformation("Virtual Play: wrote the remaining {Count} episodes of {Title}", written, show.Title);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not fill episodes of {Title}: {Message}", show.Title, ex.Message);
        }
        finally
        {
            _fills.TryRemove(dir, out _);
        }
    }

    /// <summary>
    /// Copies the poster/backdrop shown on the virtual search card onto the freshly imported real item, so TV apps
    /// don't show the new title without artwork until the background metadata refresh downloads it.
    /// </summary>
    private async Task SeedImagesAsync(string dir, Guid realId, VirtualRef r, bool isMovie, CancellationToken ct)
    {
        try
        {
            BaseItem? title = isMovie
                ? _libraryManager.GetItemById(realId)
                : (_libraryManager.FindByPath(dir, true) is { } found ? _libraryManager.GetItemById(found.Id) ?? found : null);
            var artworkRef = isMovie ? r : new VirtualRef(VirtualKind.Series, r.TmdbId);
            if (title is not null)
            {
                var changed = await SaveArtworkAsync(title, artworkRef, ImageType.Primary, "primary", ct).ConfigureAwait(false);
                changed |= await SaveArtworkAsync(title, artworkRef, ImageType.Backdrop, "backdrop", ct).ConfigureAwait(false);
                if (changed)
                {
                    await title.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, ct).ConfigureAwait(false);
                }
            }

            if (!isMovie && r.Kind == VirtualKind.Episode)
            {
                var episode = _libraryManager.GetItemById(realId);
                if (episode is not null && await SaveArtworkAsync(episode, r, ImageType.Primary, "primary", ct).ConfigureAwait(false))
                {
                    await episode.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Could not copy artwork to the imported item {RealId}: {Message}", realId, ex.Message);
        }
    }

    private async Task<bool> SaveArtworkAsync(BaseItem item, VirtualRef r, ImageType type, string imageKind, CancellationToken ct)
    {
        if (item.GetImageInfo(type, 0) is not null)
        {
            return false;
        }

        var image = await GetImageAsync(r, imageKind, 0, ct).ConfigureAwait(false);
        if (image is null)
        {
            return false;
        }

        using var stream = new MemoryStream(image.Value.Bytes);
        await _providers.SaveImage(item, stream, image.Value.ContentType, type, 0, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<BaseItem?> WaitForItemByPathAsync(string path, bool isFolder, CancellationToken ct)
    {
        for (var i = 0; i < 80; i++)
        {
            var item = _libraryManager.FindByPath(path, isFolder);
            if (item is not null)
            {
                return item;
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        return null;
    }

    // ------------------------------------------------------------------ images

    public async Task<(byte[] Bytes, string ContentType)?> GetImageAsync(VirtualRef r, string imageType, int? maxWidth, CancellationToken ct)
    {
        var paths = await GetImagePathsAsync(r, ct).ConfigureAwait(false);
        string? relative;
        string size;
        var kind = imageType.ToLowerInvariant();
        if (kind is "primary" or "thumb")
        {
            if (r.Kind == VirtualKind.Episode)
            {
                relative = paths.Still ?? paths.Backdrop ?? paths.Poster;
            }
            else
            {
                relative = kind == "primary" ? (paths.Poster ?? paths.Backdrop) : (paths.Backdrop ?? paths.Poster);
            }

            size = (maxWidth ?? 0) > 0 && maxWidth < 400 ? "w342" : "w500";
        }
        else if (kind is "backdrop" or "art" or "banner")
        {
            relative = paths.Backdrop ?? (r.Kind == VirtualKind.Episode ? paths.Still : null) ?? paths.Poster;
            size = "w780";
        }
        else if (kind == "logo")
        {
            relative = paths.Poster;
            size = "w300";
        }
        else
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(relative))
        {
            return null;
        }

        var url = $"https://image.tmdb.org/t/p/{size}{relative}";
        var cacheDir = Path.Combine(Plugin.Instance!.DataFolderPath, "virtual-images");
        var cacheFile = Path.Combine(cacheDir, Hash(url) + ".img");
        try
        {
            if (File.Exists(cacheFile))
            {
                return (await File.ReadAllBytesAsync(cacheFile, ct).ConfigureAwait(false), "image/jpeg");
            }

            using var resp = await HttpClients.Default.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Virtual image {Url} returned {Status}", url, resp.StatusCode);
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return null;
            }

            Directory.CreateDirectory(cacheDir);
            var tmp = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, cacheFile, overwrite: true);
            return (bytes, resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Virtual image {Url} failed: {Message}", url, ex.Message);
            return null;
        }
    }

    private async Task<ImagePaths> GetImagePathsAsync(VirtualRef r, CancellationToken ct)
    {
        var id = r.ToGuid();
        if (_imagePaths.TryGetValue(id, out var cached) && DateTime.UtcNow - cached.At < ImageCacheAge)
        {
            return cached;
        }

        string? poster = null, backdrop = null, still = null;
        try
        {
            switch (r.Kind)
            {
                case VirtualKind.Movie:
                {
                    var j = await _tmdb.GetMovieDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                    poster = Text(j, "poster_path");
                    backdrop = Text(j, "backdrop_path");
                    break;
                }
                case VirtualKind.Series:
                {
                    var j = await _tmdb.GetShowDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                    poster = Text(j, "poster_path");
                    backdrop = Text(j, "backdrop_path");
                    break;
                }
                case VirtualKind.Season:
                {
                    var show = await _tmdb.GetShowDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                    var seasonNode = (show["seasons"] as JsonArray ?? []).FirstOrDefault(s => (int?)s?["season_number"] == r.Season);
                    poster = Text(seasonNode, "poster_path") ?? Text(show, "poster_path");
                    backdrop = Text(show, "backdrop_path");
                    break;
                }
                case VirtualKind.Episode:
                {
                    var season = await _tmdb.GetSeasonDetailsAsync(r.TmdbId, r.Season, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                    var ep = (season["episodes"] as JsonArray ?? []).FirstOrDefault(e => (int?)e?["episode_number"] == r.Episode);
                    still = Text(ep, "still_path");
                    var show = await _tmdb.GetShowDetailsAsync(r.TmdbId, TmdbClient.CatalogLanguage, ct).ConfigureAwait(false);
                    poster = Text(show, "poster_path");
                    backdrop = Text(show, "backdrop_path");
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Virtual image paths {Ref} failed: {Message}", r, ex.Message);
        }

        var result = new ImagePaths(poster, backdrop, still, DateTime.UtcNow);
        _imagePaths[id] = result;
        return result;
    }

    private void RememberPaths(VirtualRef r, string? poster, string? backdrop, string? still)
    {
        var id = r.ToGuid();
        if (still is not null && backdrop is null && poster is null)
        {
            _imagePaths[id] = new ImagePaths(poster, backdrop, still, DateTime.UtcNow);
            return;
        }

        _imagePaths[id] = new ImagePaths(poster, backdrop, still, DateTime.UtcNow);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(HashSet<int> Movies, HashSet<int> Shows, DateTime At)> ExistingIdsAsync(CancellationToken ct)
    {
        var cache = _existing;
        if (DateTime.UtcNow - cache.At < ExistingCacheAge)
        {
            return cache;
        }

        var movies = new HashSet<int>();
        var shows = new HashSet<int>();
        try
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                Recursive = true
            });
            foreach (var item in items)
            {
                var id = TmdbIdOf(item);
                if (id <= 0)
                {
                    continue;
                }

                if (item is MediaBrowser.Controller.Entities.Movies.Movie)
                {
                    movies.Add(id);
                }
                else if (item is MediaBrowser.Controller.Entities.TV.Series)
                {
                    shows.Add(id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Virtual search: could not read the existing library ids: {Message}", ex.Message);
        }

        var value = (movies, shows, DateTime.UtcNow);
        _existing = value;
        await Task.CompletedTask.ConfigureAwait(false);
        return value;
    }

    private static int TmdbIdOf(BaseItem item)
    {
        if (item.ProviderIds is { Count: > 0 })
        {
            foreach (var key in new[] { "Tmdb", "tmdb", "TMDb" })
            {
                if (item.ProviderIds.TryGetValue(key, out var value)
                    && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    && parsed > 0)
                {
                    return parsed;
                }
            }
        }

        if (!string.IsNullOrEmpty(item.Path))
        {
            var m = TmdbFolderInPath().Match(item.Path);
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                return parsed;
            }
        }

        return 0;
    }

    private BaseItemDto NewDto(VirtualRef r, string name, string? originalTitle, string? overview, int? year, double? rating, BaseItemKind type, Guid? userId = null)
    {
        var id = r.ToGuid();
        var dto = new BaseItemDto
        {
            Id = id,
            ServerId = ServerId(),
            Name = name,
            OriginalTitle = originalTitle,
            Overview = overview,
            ProductionYear = year,
            CommunityRating = rating is double v ? (float?)v : null,
            Type = type,
            IsFolder = type is BaseItemKind.Series or BaseItemKind.Season,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Tmdb"] = r.TmdbId.ToString(CultureInfo.InvariantCulture)
            },
            ImageTags = new Dictionary<ImageType, string>(),
            BackdropImageTags = [],
            UserData = new UserItemDataDto
            {
                ItemId = id,
                Key = id.ToString("N"),
                Played = false,
                PlayCount = 0,
                PlaybackPositionTicks = 0,
                IsFavorite = IsFavorite(userId, id)
            }
        };
        if (r.Kind == VirtualKind.Episode)
        {
            dto.MediaType = MediaType.Video;
        }
        else
        {
            dto.MediaType = MediaType.Video;
        }

        return dto;
    }

    private static void ApplyImages(BaseItemDto dto, VirtualRef r, string? poster, string? backdrop)
    {
        if (!string.IsNullOrEmpty(poster))
        {
            dto.ImageTags[ImageType.Primary] = Tag(poster);
            dto.PrimaryImageAspectRatio = 0.6666666666666666;
        }

        if (!string.IsNullOrEmpty(backdrop))
        {
            dto.BackdropImageTags = [Tag(backdrop)];
        }
    }

    private string ServerId()
    {
        if (_serverId is not null)
        {
            return _serverId;
        }

        try
        {
            var file = Path.Combine(_paths.DataPath, "device.txt");
            _serverId = File.Exists(file) ? File.ReadAllText(file).Trim() : string.Empty;
        }
        catch (Exception)
        {
            _serverId = string.Empty;
        }

        return _serverId;
    }

    private static string Tag(string path) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(path)))[..12].ToLowerInvariant();

    private static string Hash(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static long? RuntimeTicks(int? minutes) => minutes is > 0 ? minutes.Value * 60L * TimeSpan.TicksPerSecond : null;

    private static string? Text(JsonNode? node, string key) => node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) ? Clean(value) : null;

    private static string? Clean(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static int? Int(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(key, out var value) || value is null)
        {
            return null;
        }

        try
        {
            return (int?)value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static double? Double(JsonNode? node, string key)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(key, out var value) || value is null)
        {
            return null;
        }

        try
        {
            return (double?)value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int? Year(string? date) => ParseDate(date)?.Year;

    private static DateTime? ParseDate(string? date) =>
        DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value)
            ? value
            : null;

    private static string[] JsonArrayNames(JsonNode? node, string key = "name") =>
        (node as JsonArray ?? [])
            .Select(x => Text(x, key))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .ToArray();

    private static string[] Strings(JsonNode? node) =>
        (node as JsonArray ?? [])
            .Select(x => Clean(x))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .ToArray();

    private ConcurrentDictionary<Guid, VirtualImport> LoadImports()
    {
        try
        {
            var path = ImportsFile;
            if (File.Exists(path)
                && JsonSerializer.Deserialize<Dictionary<Guid, VirtualImport>>(File.ReadAllText(path)) is { } data)
            {
                return new ConcurrentDictionary<Guid, VirtualImport>(data.Where(kv => DateTime.UtcNow - kv.Value.At < TimeSpan.FromDays(120)));
            }
        }
        catch (Exception)
        {
            // A broken map only means progress for old virtual ids is not linked.
        }

        return new ConcurrentDictionary<Guid, VirtualImport>();
    }

    private static string ImportsFile => Path.Combine(Plugin.Instance!.DataFolderPath, "virtual-imports.json");

    private void RecordImport(Guid virtualId, Guid realId, string dir)
    {
        _imports[virtualId] = new VirtualImport(realId, dir, DateTime.UtcNow);
        SaveImports();
    }

    private void SaveImports()
    {
        lock (_importsSaveLock)
        {
            try
            {
                var path = ImportsFile;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var data = _imports.Where(kv => DateTime.UtcNow - kv.Value.At < TimeSpan.FromDays(120)).ToDictionary(kv => kv.Key, kv => kv.Value);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(data));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception)
            {
                // Not critical for playback.
            }
        }
    }

    [GeneratedRegex(@"\[tmdbid-(\d+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex TmdbFolderInPath();
}
