using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.P2PStream.Api;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PStream.Virtual;

/// <summary>
/// MVC filter for virtual search items: search results, title pages, posters, seasons/episodes, playback info, and
/// mapping playback progress of a just-imported virtual title to the real library item created on Play.
/// </summary>
public sealed class VirtualSearchFilter : IAsyncActionFilter
{
    private static readonly TimeSpan SearchBudget = TimeSpan.FromSeconds(7);
    private static readonly Regex UncataloguedFolderName = new(@"^(?<name>.+?) \((?<year>\d{4})\) \[tmdbid-\d+\]$", RegexOptions.Compiled);
    private readonly VirtualSearchService _service;
    private readonly ILogger<VirtualSearchFilter> _logger;

    public VirtualSearchFilter(VirtualSearchService service, ILogger<VirtualSearchFilter> logger)
    {
        _service = service;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var path = http.Request.Path.Value ?? string.Empty;
        var method = http.Request.Method;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Collections and playlists only accept real library item ids: when a virtual search card is added, import the
        // title like Play/favorite does and pass the new real item id on to Jellyfin.
        if (HttpMethods.IsPost(method) && segments.Length > 0
            && (string.Equals(segments[0], "Collections", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[0], "Playlists", StringComparison.OrdinalIgnoreCase)))
        {
            await RewriteMembershipIdsAsync(context, http, http.RequestAborted).ConfigureAwait(false);
        }

        // After Play, TV apps keep the virtual item id from the page and ask Jellyfin's streaming endpoints for
        // /Videos/{virtualId}/stream (and HLS variants). The title was imported as a real library item, so answer those
        // from the real item instead of failing with "item not found".
        if (TryRewriteVirtualVideoPath(context, segments))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Jellyfin's search bar (web and Swiftfin): add virtual TMDB cards to the normal answer, never to the library.
        if (HttpMethods.IsGet(method) && TryGetSearchTerm(http.Request, out var term, out var isHints))
        {
            Task<List<Catalog.TmdbSearchResult>>? searchTask = null;
            if (Plugin.Instance?.Configuration.SearchIntegration != false && _service != null)
            {
                searchTask = _service.SearchAsync(term, http.RequestAborted);
            }

            var executed = await next().ConfigureAwait(false);
            if (searchTask is not null && executed.Result is ObjectResult result && result.StatusCode is null or 200)
            {
                try
                {
                    var found = await searchTask.WaitAsync(SearchBudget, http.RequestAborted).ConfigureAwait(false);
                    if (found.Count > 0)
                    {
                        InjectSearch(http.Request, executed, result, found, isHints);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("Virtual search {Term} skipped: {Message}", term, ex.Message);
                }
                catch (OperationCanceledException)
                {
                    // client went away
                }
            }

            return;
        }

        // Progress/start/stop of a virtual title: map its virtual id to the real item created on Play and reset the
        // inactivity clock. Clients keep using the virtual id in their session after PlaybackInfo has been answered.
        if (IsSessionPlayingPath(segments) && TryRewriteSessionItem(context))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Swiftfin marks a virtual title favorite through /UserFavoriteItems/{itemId} (POST/DELETE) — Jellyfin itself
        // would return 404 for an id that isn't in its database. Keep virtual favorites per user in the plugin.
        if ((HttpMethods.IsPost(method) || HttpMethods.IsDelete(method)) && TryGetFavoriteItemId(segments, out var favoriteIdText)
            && Guid.TryParse(favoriteIdText, out var favoriteGuid) && VirtualRef.TryDecode(favoriteGuid, out var favoriteRef))
        {
            var favoriteUserId = await UserIdAsync(http).ConfigureAwait(false);
            if (favoriteUserId is null)
            {
                context.Result = new UnauthorizedResult();
                return;
            }

            var favorite = HttpMethods.IsPost(method);
            _service.SetFavorite(favoriteUserId.Value, favoriteGuid, favorite);
            _logger.LogInformation("Virtual favorite set to {Favorite} for {ItemId} by {UserId}", favorite, favoriteGuid, favoriteUserId);
            if (favorite && favoriteRef.Kind is VirtualKind.Movie or VirtualKind.Series or VirtualKind.Episode)
            {
                // Favoriting a search card adds the title to the library too (like Play, without starting playback).
                try
                {
                    var favorited = await _service.EnsurePlayImportAsync(favoriteRef, favoriteGuid, CancellationToken.None, favoriteUserId).ConfigureAwait(false);
                    if (favorited is { } real)
                    {
                        _logger.LogInformation("Virtual favorite imported {ItemId} as {RealId}", favoriteGuid, real.RealId);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Could not add favorited virtual item {ItemId} to the library: {Message}", favoriteGuid, ex.Message);
                }
            }
            else if (!favorite && favoriteRef.Kind is VirtualKind.Movie or VirtualKind.Series or VirtualKind.Episode)
            {
                await _service.SyncUnfavoriteAsync(favoriteRef, favoriteGuid, favoriteUserId.Value).ConfigureAwait(false);
            }

            var favoriteDto = await _service.GetItemAsync(favoriteRef, http.RequestAborted, favoriteUserId).ConfigureAwait(false);
            var favoriteData = favoriteDto?.UserData ?? new UserItemDataDto
            {
                ItemId = favoriteGuid,
                Key = favoriteGuid.ToString("N"),
                IsFavorite = favorite
            };
            context.Result = new ObjectResult(favoriteData) { StatusCode = 200 };
            return;
        }

        // A virtual series has no watched episodes yet: don't show the library's Next Up row on its page.
        if (HttpMethods.IsGet(method) && path.EndsWith("/Shows/NextUp", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(http.Request.Query["SeriesId"].ToString(), out var nextUpSeriesId)
            && VirtualRef.TryDecode(nextUpSeriesId, out var nextUpRef) && nextUpRef.Kind == VirtualKind.Series)
        {
            context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 0, Array.Empty<BaseItemDto>())) { StatusCode = 200 };
            return;
        }

        // Swiftfin opens a series/season with GET /Items?parentId=<virtual id>&includeItemTypes=Season (or Episode).
        // Jellyfin's own ItemsController rejects a parent id that isn't in its database, so answer it virtually.
        if (HttpMethods.IsGet(method) && path.EndsWith("/Items", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(http.Request.Query["parentId"].ToString(), out var parentGuid)
            && VirtualRef.TryDecode(parentGuid, out var parentRef))
        {
            if (parentRef.Kind == VirtualKind.Series)
            {
                var include = http.Request.Query["includeItemTypes"].ToString();
                if (include.Contains("Episode", StringComparison.OrdinalIgnoreCase) && !include.Contains("Season", StringComparison.OrdinalIgnoreCase))
                {
                    var allEpisodes = await _service.GetEpisodesAsync(parentRef.TmdbId, null, http.RequestAborted).ConfigureAwait(false);
                    context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, allEpisodes.Count, allEpisodes)) { StatusCode = 200 };
                    return;
                }

                var seasons = await _service.GetSeasonsAsync(parentRef.TmdbId, http.RequestAborted).ConfigureAwait(false);
                context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, seasons.Count, seasons)) { StatusCode = 200 };
                return;
            }

            if (parentRef.Kind == VirtualKind.Season)
            {
                var seasonEpisodes = await _service.GetEpisodesAsync(parentRef.TmdbId, parentRef.Season, http.RequestAborted).ConfigureAwait(false);
                context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, seasonEpisodes.Count, seasonEpisodes)) { StatusCode = 200 };
                return;
            }

            context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 0, Array.Empty<BaseItemDto>())) { StatusCode = 200 };
            return;
        }

        // /Shows/{seriesId}/Seasons and /Shows/{seriesId}/Episodes
        if (HttpMethods.IsGet(method) && TryGetSeriesId(segments, out var seriesSegment, out var seriesId, out var showAction))
        {
            if (VirtualRef.TryDecode(seriesId, out var seriesRef))
            {
                if (showAction == "Seasons" && seriesRef.Kind == VirtualKind.Series)
                {
                    var seasons = await _service.GetSeasonsAsync(seriesRef.TmdbId, http.RequestAborted).ConfigureAwait(false);
                    context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, seasons.Count, seasons)) { StatusCode = 200 };
                    return;
                }

                if (showAction == "Episodes" && seriesRef.Kind is VirtualKind.Series or VirtualKind.Season)
                {
                    int? seasonNumber = seriesRef.Kind == VirtualKind.Season ? seriesRef.Season : null;
                    var seasonIdText = http.Request.Query["seasonId"].ToString();
                    if (seasonNumber is null && Guid.TryParse(seasonIdText, out var seasonGuid) && VirtualRef.TryDecode(seasonGuid, out var seasonRef) && seasonRef.Kind == VirtualKind.Season)
                    {
                        seasonNumber = seasonRef.Season;
                    }
                    else if (seasonNumber is null && int.TryParse(http.Request.Query["season"].ToString(), out var sn))
                    {
                        seasonNumber = sn;
                    }

                    var episodes = await _service.GetEpisodesAsync(seriesRef.TmdbId, seasonNumber, http.RequestAborted).ConfigureAwait(false);
                    context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, episodes.Count, episodes)) { StatusCode = 200 };
                    return;
                }
            }
        }

        // /Items/{itemId}[/Images/... | /PlaybackInfo]
        if (TryGetItemPath(segments, out var itemSegmentIndex, out var itemIdText, out var tail))
        {
            var hasGuid = Guid.TryParse(itemIdText, out var itemGuid);
            if (hasGuid && VirtualRef.TryDecode(itemGuid, out var itemRef))
            {
                if (tail.Count >= 1 && string.Equals(tail[0], "Images", StringComparison.OrdinalIgnoreCase))
                {
                    if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
                    {
                        var imageType = tail.Count > 1 ? tail[1] : "Primary";
                        var width = ParseInt(http.Request.Query["maxWidth"].ToString()) ?? ParseInt(http.Request.Query["width"].ToString());
                        var image = await _service.GetImageAsync(itemRef, imageType, width, http.RequestAborted).ConfigureAwait(false);
                        if (image is null)
                        {
                            context.Result = new NotFoundResult();
                        }
                        else
                        {
                            context.Result = new FileContentResult(image.Value.Bytes, image.Value.ContentType);
                        }

                        return;
                    }

                    _logger.LogInformation("Virtual image request unhandled: {Method} {Path}", method, path);
                    context.Result = new NotFoundResult();
                    return;
                }

                if (tail.Count == 0 && HttpMethods.IsGet(method))
                {
                    var viewerId = await UserIdAsync(http).ConfigureAwait(false);
                    var dto = await _service.GetItemAsync(itemRef, http.RequestAborted, viewerId).ConfigureAwait(false);
                    context.Result = dto is null ? new NotFoundResult() : new ObjectResult(dto) { StatusCode = 200 };
                    return;
                }

                if (tail.Count >= 1 && string.Equals(tail[0], "PlaybackInfo", StringComparison.OrdinalIgnoreCase))
                {
                    if (HttpMethods.IsGet(method))
                    {
                        // Title page / clients asking for play info without pressing Play: answer with virtual sources,
                        // without importing anything into the library.
                        var info = await _service.VirtualPlaybackInfoAsync(itemRef, itemRef, itemGuid, http.Request, http.RequestAborted).ConfigureAwait(false);
                        context.Result = new ObjectResult(info) { StatusCode = 200 };
                        return;
                    }

                    if (HttpMethods.IsPost(method))
                    {
                        // This is Play: add the title to the library now, then let Jellyfin play the real item.
                        if (await HandlePlayAsync(context, itemGuid, itemRef).ConfigureAwait(false))
                        {
                            await next().ConfigureAwait(false);
                            return;
                        }

                        _logger.LogWarning("Virtual Play: could not add {Ref} to the library, serving the virtual stream instead", itemRef);
                        var fallback = await _service.VirtualPlaybackInfoAsync(itemRef, itemRef, itemGuid, http.Request, http.RequestAborted).ConfigureAwait(false);
                        context.Result = new ObjectResult(fallback) { StatusCode = 200 };
                        return;
                    }
                }

                // Benign companion calls made by Jellyfin Web/Swiftfin on a detail page: answer empty instead of 404.
                if (tail.Count >= 1 && HttpMethods.IsGet(method))
                {
                    var sub = tail[0].ToLowerInvariant();
                    if (sub == "ancestors")
                    {
                        context.Result = new ObjectResult(Array.Empty<BaseItemDto>()) { StatusCode = 200 };
                        return;
                    }

                    if (sub is "similar" or "collections" or "intros" or "localtrailers" or "specialfeatures")
                    {
                        context.Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 0, Array.Empty<BaseItemDto>())) { StatusCode = 200 };
                        return;
                    }

                    if (sub == "thememedia")
                    {
                        var empty = new { Items = Array.Empty<BaseItemDto>(), TotalRecordCount = 0, StartIndex = 0, OwnerId = itemGuid.ToString("N") };
                        context.Result = new ObjectResult(new { ThemeVideosResult = empty, ThemeSongsResult = empty, SoundtrackSongsResult = empty }) { StatusCode = 200 };
                        return;
                    }
                }

                _logger.LogInformation("Virtual request unhandled: {Method} {Path} ({Tail})", method, path, string.Join('/', tail));
                await next().ConfigureAwait(false);
                return;
            }

            if (hasGuid && VirtualVersionRegistry.TryGet(itemGuid, out var ownerVirtualId, out var releaseId)
                && VirtualRef.TryDecode(ownerVirtualId, out var ownerRef)
                && tail.Count == 0 && HttpMethods.IsGet(method))
            {
                // Apps look a chosen version up as an item before playing; answer with the virtual title it belongs to.
                var ownerViewer = await UserIdAsync(http).ConfigureAwait(false);
                var dto = await _service.GetItemAsync(ownerRef, http.RequestAborted, ownerViewer).ConfigureAwait(false);
                if (dto is not null)
                {
                    var chosenSource = dto.MediaSources?.FirstOrDefault(s => string.Equals(s.Id, itemGuid.ToString("N"), StringComparison.OrdinalIgnoreCase));
                    if (chosenSource?.MediaStreams is { Count: > 0 })
                    {
                        dto.MediaStreams = chosenSource.MediaStreams.ToArray();
                    }

                    context.Result = new ObjectResult(dto) { StatusCode = 200 };
                    return;
                }

                context.Result = new NotFoundResult();
                return;
            }

            // Item pages of titles imported into the plugin's catalog: if a metadata refresh cleared Jellyfin's
            // cached user data, the page would show the favorite heart off even though the database has it on.
            if (hasGuid && tail.Count == 0 && HttpMethods.IsGet(method))
            {
                var executed = await next().ConfigureAwait(false);
                if (executed.Result is ObjectResult { Value: BaseItemDto realDto } realResult && realDto.UserData is not null
                    && realResult.StatusCode is null or 200)
                {
                    var realViewer = await UserIdAsync(http).ConfigureAwait(false);
                    if (realViewer is not null && _service.GetRealUserData(realViewer.Value, realDto.Id) is { } current)
                    {
                        realDto.UserData.IsFavorite = current.IsFavorite;
                        realDto.UserData.Played = current.Played;
                        realDto.UserData.PlayCount = current.PlayCount;
                        realDto.UserData.PlaybackPositionTicks = current.PlaybackPositionTicks;
                        realDto.UserData.LastPlayedDate = current.LastPlayedDate;
                        realDto.UserData.Rating = current.Rating;
                    }
                }

                return;
            }
        }

        await next().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ search injection

    private void InjectSearch(HttpRequest request, ActionExecutedContext executed, ObjectResult result, List<Catalog.TmdbSearchResult> found, bool isHints)
    {
        var types = request.Query["includeItemTypes"].ToString();
        var wantsMovie = types.Length == 0 || types.Contains("Movie", StringComparison.OrdinalIgnoreCase);
        var wantsShow = types.Length == 0 || types.Contains("Series", StringComparison.OrdinalIgnoreCase);
        if (!wantsMovie && !wantsShow)
        {
            return;
        }

        // Don't add a virtual card for a title this same answer already has as a real library item. If Jellyfin's own
        // search missed an imported title (e.g. "Дневники вампиров" vs the stored "Дневники вампира"), the virtual
        // card still appears, so the title remains findable.
        var realTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string TitleKey(string? name, int? year) => (name ?? string.Empty).Trim() + "|" + (year?.ToString() ?? string.Empty);
        if (isHints && result.Value is SearchHintResult realHints)
        {
            foreach (var hint in realHints.SearchHints)
            {
                realTitles.Add(TitleKey(hint.Name, hint.ProductionYear));
            }
        }
        else if (!isHints && result.Value is QueryResult<BaseItemDto> realQuery)
        {
            foreach (var item in realQuery.Items ?? [])
            {
                realTitles.Add(TitleKey(item.Name, item.ProductionYear));
                if (item.Name is { } name && UncataloguedFolderName.Match(name) is { Success: true } folder)
                {
                    int? year = int.TryParse(folder.Groups["year"].Value, out var parsedYear) ? parsedYear : item.ProductionYear;
                    realTitles.Add(TitleKey(folder.Groups["name"].Value, year));
                }
            }
        }

        var picked = found
            .Where(r => (r.IsMovie && wantsMovie) || (!r.IsMovie && wantsShow))
            .Where(r => !realTitles.Contains(TitleKey(r.Title, r.Year)))
            .ToList();
        if (picked.Count == 0)
        {
            return;
        }

        var startIndex = ParseInt(request.Query["startIndex"].ToString()) ?? 0;
        if (startIndex > 0)
        {
            return;
        }

        var searchUserId = QueryUserId(request);
        if (isHints)
        {
            if (result.Value is SearchHintResult hints)
            {
                var combined = hints.SearchHints.Concat(picked.Select(_service.ToSearchHint)).ToList();
                executed.Result = new ObjectResult(new SearchHintResult(combined, hints.TotalRecordCount + picked.Count)) { StatusCode = 200 };
            }

            return;
        }

        if (result.Value is QueryResult<BaseItemDto> query)
        {
            var combined = (query.Items ?? []).Concat(picked.Select(r => _service.ToSearchDto(r, searchUserId))).ToList();
            if (combined.Count == (query.Items?.Count ?? 0))
            {
                return;
            }

            executed.Result = new ObjectResult(new QueryResult<BaseItemDto>(query.StartIndex, combined.Count, combined)) { StatusCode = 200 };
        }
    }

    // ------------------------------------------------------------------ play import / version choice

    private async Task<bool> HandlePlayAsync(ActionExecutingContext context, Guid virtualItemId, VirtualRef itemRef)
    {
        if (!VirtualRef.TryDecode(virtualItemId, out var requestedRef))
        {
            return false;
        }

        var chosen = GetChosenMediaSourceId(context);
        string? releaseId = null;
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            if (Guid.TryParse(chosen, out var chosenGuid))
            {
                if (VirtualVersionRegistry.TryGet(chosenGuid, out var ownerId, out var foundRelease)
                    && (ownerId == virtualItemId || ownerId == requestedRef.ToGuid()))
                {
                    releaseId = foundRelease;
                }
                else if (chosenGuid != virtualItemId)
                {
                    // A version id that isn't ours: treat as Auto rather than break playback.
                    releaseId = null;
                }
            }
            else if (!string.Equals(chosen, virtualItemId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                releaseId = chosen; // plain release id (older pages/apps)
            }
        }

        var playUserId = await UserIdAsync(context.HttpContext).ConfigureAwait(false);
        _service.Prewarm(requestedRef, releaseId);
        var imported = await _service.EnsurePlayImportAsync(requestedRef, virtualItemId, context.HttpContext.RequestAborted, playUserId).ConfigureAwait(false);
        if (imported is null)
        {
            return false;
        }

        var (realId, _) = imported.Value;
        var targetSourceId = releaseId ?? realId.ToString("N");
        context.ActionArguments["itemId"] = realId;
        if (context.ActionArguments.ContainsKey("mediaSourceId"))
        {
            context.ActionArguments["mediaSourceId"] = targetSourceId;
        }

        foreach (var arg in context.ActionArguments.Values)
        {
            if (arg is null)
            {
                continue;
            }

            var prop = arg.GetType().GetProperty("MediaSourceId", BindingFlags.Public | BindingFlags.Instance);
            if (prop is { CanWrite: true } && prop.PropertyType == typeof(string))
            {
                prop.SetValue(arg, targetSourceId);
            }
        }

        _logger.LogInformation(
            "Virtual Play for {Ref} ({VirtualId}): imported as {RealId}, release {Release}",
            itemRef,
            virtualItemId,
            realId,
            releaseId ?? "Auto");
        return true;
    }

    private static string? GetChosenMediaSourceId(ActionExecutingContext context)
    {
        string? chosen = null;
        if (context.ActionArguments.TryGetValue("mediaSourceId", out var q) && q is string s && !string.IsNullOrWhiteSpace(s))
        {
            chosen = s;
        }

        foreach (var arg in context.ActionArguments.Values)
        {
            if (arg is null)
            {
                continue;
            }

            var prop = arg.GetType().GetProperty("MediaSourceId", BindingFlags.Public | BindingFlags.Instance);
            if (prop is { CanRead: true } && prop.PropertyType == typeof(string))
            {
                if (prop.GetValue(arg) is string value && !string.IsNullOrWhiteSpace(value))
                {
                    chosen = value;
                    break;
                }
            }
        }

        return chosen;
    }

    // ------------------------------------------------------------------ collections / playlists

    private async Task RewriteMembershipIdsAsync(ActionExecutingContext context, HttpContext http, CancellationToken ct)
    {
        var virtualIds = new HashSet<Guid>();
        foreach (var value in context.ActionArguments.Values)
        {
            CollectVirtualIds(value, virtualIds);
        }

        if (virtualIds.Count == 0)
        {
            return;
        }

        var userId = await UserIdAsync(http).ConfigureAwait(false);
        var map = new Dictionary<Guid, Guid>();
        foreach (var virtualId in virtualIds)
        {
            if (!VirtualRef.TryDecode(virtualId, out var r)
                || r.Kind is not (VirtualKind.Movie or VirtualKind.Series or VirtualKind.Episode))
            {
                continue;
            }

            try
            {
                var imported = await _service.EnsurePlayImportAsync(r, virtualId, CancellationToken.None, userId).ConfigureAwait(false);
                if (imported is { } ok)
                {
                    var realId = _service.ResolveLibraryItemId(r, ok);
                    map[virtualId] = realId;
                    _logger.LogInformation("Virtual item {VirtualId} imported as {RealId} for a collection or playlist", virtualId, realId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not import virtual item {VirtualId} for a collection or playlist: {Message}", virtualId, ex.Message);
            }
        }

        if (map.Count == 0)
        {
            return;
        }

        foreach (var key in context.ActionArguments.Keys.ToList())
        {
            var original = context.ActionArguments[key];
            var rewritten = RewriteMembershipValue(original, map);
            if (!ReferenceEquals(rewritten, original))
            {
                context.ActionArguments[key] = rewritten;
            }
        }
    }

    private static void CollectVirtualIds(object? value, HashSet<Guid> ids)
    {
        if (value is null)
        {
            return;
        }

        if (value is Guid guid)
        {
            if (VirtualRef.TryDecode(guid, out _))
            {
                ids.Add(guid);
            }

            return;
        }

        if (value is string text)
        {
            if (Guid.TryParse(text, out var parsed) && VirtualRef.TryDecode(parsed, out _))
            {
                ids.Add(parsed);
            }

            return;
        }

        if (value is IEnumerable items)
        {
            foreach (var item in items)
            {
                CollectVirtualIds(item, ids);
            }

            return;
        }

        var type = value.GetType();
        if (type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
        {
            return;
        }

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.CanRead && prop.GetIndexParameters().Length == 0
                && prop.Name is "Ids" or "ItemIds" or "ItemIdList")
            {
                CollectVirtualIds(prop.GetValue(value), ids);
            }
        }
    }

    private static object RewriteMembershipValue(object? value, IReadOnlyDictionary<Guid, Guid> map)
    {
        if (value is null)
        {
            return null!;
        }

        if (value is Guid guid)
        {
            return map.TryGetValue(guid, out var realGuid) ? realGuid : value;
        }

        if (value is string text)
        {
            if (Guid.TryParse(text, out var parsed) && map.TryGetValue(parsed, out var realText))
            {
                return text.Length == 32 ? realText.ToString("N") : realText.ToString();
            }

            return value;
        }

        if (value is string)
        {
            return value;
        }

        if (value is Guid[] guidArray)
        {
            var changed = false;
            var result = new Guid[guidArray.Length];
            for (var i = 0; i < guidArray.Length; i++)
            {
                if (map.TryGetValue(guidArray[i], out var mapped))
                {
                    result[i] = mapped;
                    changed = true;
                }
                else
                {
                    result[i] = guidArray[i];
                }
            }

            return changed ? result : value;
        }

        if (value is string[] stringArray)
        {
            var changed = false;
            var result = new string[stringArray.Length];
            for (var i = 0; i < stringArray.Length; i++)
            {
                var mapped = RewriteMembershipValue(stringArray[i], map);
                result[i] = (string)mapped;
                changed |= !ReferenceEquals(mapped, stringArray[i]);
            }

            return changed ? result : value;
        }

        if (value is IEnumerable enumerable)
        {
            var items = new List<Guid>();
            var changed = false;
            foreach (var item in enumerable)
            {
                if (item is Guid itemGuid)
                {
                    if (map.TryGetValue(itemGuid, out var mapped))
                    {
                        items.Add(mapped);
                        changed = true;
                    }
                    else
                    {
                        items.Add(itemGuid);
                    }
                }
                else
                {
                    return value;
                }
            }

            return changed ? items : value;
        }

        var type = value.GetType();
        if (type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
        {
            return value;
        }

        var changedDto = false;
        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length != 0
                || prop.Name is not ("Ids" or "ItemIds" or "ItemIdList"))
            {
                continue;
            }

            var original = prop.GetValue(value);
            var rewritten = RewriteMembershipValue(original, map);
            if (ReferenceEquals(rewritten, original))
            {
                continue;
            }

            object? assignable = rewritten;
            if (!prop.PropertyType.IsInstanceOfType(assignable))
            {
                if (prop.PropertyType == typeof(Guid[]) && assignable is List<Guid> list)
                {
                    assignable = list.ToArray();
                }
                else if (prop.PropertyType == typeof(string[]) && assignable is List<string> strings)
                {
                    assignable = strings.ToArray();
                }
                else
                {
                    assignable = null;
                }
            }

            if (assignable is not null)
            {
                prop.SetValue(value, assignable);
                changedDto = true;
            }
        }

        return changedDto ? value : value;
    }

    // ------------------------------------------------------------------ stream path rewrite

    private bool TryRewriteVirtualVideoPath(ActionExecutingContext context, string[] segments)
    {
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!string.Equals(segments[i], "Videos", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(segments[i], "Audio", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!Guid.TryParse(segments[i + 1], out var virtualId) || !VirtualRef.TryDecode(virtualId, out _)
                || !_service.TryMapVirtualToReal(virtualId, out var realId))
            {
                continue;
            }

            var changed = false;
            foreach (var key in context.ActionArguments.Keys.ToList())
            {
                var value = context.ActionArguments[key];
                if (value is Guid guid && guid == virtualId)
                {
                    context.ActionArguments[key] = realId;
                    changed = true;
                }
                else if (value is string text
                    && (string.Equals(text, virtualId.ToString("N"), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(text, virtualId.ToString(), StringComparison.OrdinalIgnoreCase)))
                {
                    context.ActionArguments[key] = realId.ToString("N");
                    changed = true;
                }
            }

            context.RouteData.Values["itemId"] = realId;
            context.HttpContext.Request.RouteValues["itemId"] = realId;
            if (changed)
            {
                _logger.LogInformation("Virtual stream request {Path}: using real item {RealId}", context.HttpContext.Request.Path, realId);
            }

            return changed;
        }

        return false;
    }

    // ------------------------------------------------------------------ session progress rewrite

    private bool TryRewriteSessionItem(ActionExecutingContext context)
    {
        var changed = false;
        foreach (var arg in context.ActionArguments.Values)
        {
            if (arg is null)
            {
                continue;
            }

            var prop = arg.GetType().GetProperty("ItemId", BindingFlags.Public | BindingFlags.Instance);
            if (prop is not { CanRead: true, CanWrite: true } || prop.PropertyType != typeof(Guid))
            {
                continue;
            }

            if (prop.GetValue(arg) is Guid itemId && _service.TryMapVirtualToReal(itemId, out var realId))
            {
                prop.SetValue(arg, realId);
                _service.TouchVirtual(itemId);
                changed = true;
            }
        }

        return changed;
    }

    // ------------------------------------------------------------------ path helpers

    private static bool TryGetFavoriteItemId(string[] segments, out string itemId)
    {
        itemId = string.Empty;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "UserFavoriteItems", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[i], "FavoriteItems", StringComparison.OrdinalIgnoreCase))
            {
                itemId = segments[i + 1];
                return true;
            }
        }

        return false;
    }

    private static Guid? QueryUserId(HttpRequest request) =>
        Guid.TryParse(request.Query["userId"].ToString(), out var userId) ? userId : null;

    private async Task<Guid?> UserIdAsync(HttpContext http)
    {
        var fromQuery = QueryUserId(http.Request);
        if (fromQuery is not null)
        {
            return fromQuery;
        }

        try
        {
            var auth = http.RequestServices.GetService<IAuthorizationContext>();
            return auth is null ? null : (await auth.GetAuthorizationInfo(http).ConfigureAwait(false)).User?.Id;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryGetSearchTerm(HttpRequest request, out string term, out bool isHints)
    {
        term = string.Empty;
        isHints = false;
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.Path.Value ?? string.Empty;
        var items = path.EndsWith("/Items", StringComparison.OrdinalIgnoreCase);
        isHints = path.EndsWith("/Search/Hints", StringComparison.OrdinalIgnoreCase);
        if (!items && !isHints)
        {
            return false;
        }

        var value = request.Query["searchTerm"].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var types = request.Query["includeItemTypes"].ToString();
        if (types.Length > 0 && !types.Contains("Movie", StringComparison.OrdinalIgnoreCase) && !types.Contains("Series", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Requests such as the "Videos" section explicitly exclude movies/episodes or restrict media types: never
        // inject virtual titles into them.
        var exclude = request.Query["excludeItemTypes"].ToString();
        if (types.Length == 0 && exclude.Length > 0
            && (exclude.Contains("Movie", StringComparison.OrdinalIgnoreCase)
                || exclude.Contains("Series", StringComparison.OrdinalIgnoreCase)
                || exclude.Contains("Episode", StringComparison.OrdinalIgnoreCase)
                || exclude.Contains("TvChannel", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        term = value.Trim();
        return term.Length >= 2;
    }

    private static bool TryGetItemPath(string[] segments, out int itemsIndex, out string id, out List<string> tail)
    {
        id = string.Empty;
        tail = [];
        itemsIndex = -1;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "Items", StringComparison.OrdinalIgnoreCase))
            {
                itemsIndex = i;
                id = segments[i + 1];
                tail = segments.Skip(i + 2).ToList();
                return true;
            }
        }

        return false;
    }

    private static bool TryGetSeriesId(string[] segments, out string seriesSegment, out Guid seriesId, out string showAction)
    {
        seriesSegment = string.Empty;
        seriesId = Guid.Empty;
        showAction = string.Empty;
        for (var i = 0; i < segments.Length - 2; i++)
        {
            if (!string.Equals(segments[i], "Shows", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var action = segments[i + 2];
            if ((string.Equals(action, "Seasons", StringComparison.OrdinalIgnoreCase) || string.Equals(action, "Episodes", StringComparison.OrdinalIgnoreCase))
                && Guid.TryParse(segments[i + 1], out seriesId))
            {
                seriesSegment = segments[i + 1];
                showAction = action == "Seasons" || action == "seasons" ? "Seasons" : "Episodes";
                return true;
            }
        }

        return false;
    }

    private static bool IsSessionPlayingPath(string[] segments)
    {
        if (segments.Length >= 2 && string.Equals(segments[0], "Sessions", StringComparison.OrdinalIgnoreCase) && string.Equals(segments[1], "Playing", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length == 2 || string.Equals(segments[2], "Progress", StringComparison.OrdinalIgnoreCase) || string.Equals(segments[2], "Stopped", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static int? ParseInt(string? value) => int.TryParse(value, out var i) ? i : null;
}
