using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.P2PStream.Providers;

/// <summary>
/// Filters and orders search results according to the user's preferences.
/// </summary>
public static partial class ReleaseRanker
{
    /// <summary>Release types, as shown on the config page. Order matters: the first match wins.</summary>
    public static readonly (string Id, string Label, Regex Pattern)[] ReleaseTypes =
    [
        ("cam", "Cam/HDCam", new Regex(@"\b(cam|camrip|hdcam|cam-?rip)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("telesync", "TeleSync/TS/TC", new Regex(@"\b(ts|telesync|hd-?ts|tc|telecine|hd-?tc|pdvd)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("dvdscr", "DVDScr", new Regex(@"\b(dvdscr|dvd-?screener)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("screener", "Screener/SCR", new Regex(@"\b(scr|screener|bdscr|webscr)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("3d", "3D", new Regex(@"\b(3d|sbs|h-?sbs|half-?ou)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("bluray", "BRRip/BDRip/BluRay", new Regex(@"\b(blu-?ray|bdrip|brrip|bdremux|remux|bd25|bd50|bdmv)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("webdl", "WEB-DL/WEBRip", new Regex(@"\b(web-?dl|webrip|web-?rip|web)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hdrip", "HDRip", new Regex(@"\bhd-?rip\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("hdtv", "HDTV", new Regex(@"\b(hdtv|pdtv|sdtv|dsr|tvrip)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        ("dvdrip", "DVDRip", new Regex(@"\b(dvdrip|dvd-?rip|dvd5|dvd9|dvd)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
    ];

    /// <summary>Bump when the ranking rules change, so picks Auto made under the old rules are made again.</summary>
    private const int RulesVersion = 8; // 2: foreign-language releases rank lower (0.9.4); 3: untagged releases count as SD; 4-5: stale counts discounted; 6: releases of other titles are filtered out; 7: zero-based packs shift the episode number; 8: worded/separated/concatenated episode names

    /// <summary>
    /// Identifies the rules and settings that decide Auto's pick, including every filter (a release a filter now excludes
    /// must not stay picked). A pick Auto remembered under a different stamp is
    /// dropped and made again (picks someone chose in the Version menu are kept).
    /// </summary>
    public static string RulesStamp()
    {
        var c = Plugin.Instance!.Configuration;
        static string List<T>(IEnumerable<T>? values) => values is null ? string.Empty : string.Join(',', values.Select(v => v?.ToString()?.Trim().ToLowerInvariant()).Order(StringComparer.Ordinal));
        return string.Join(
            '|',
            RulesVersion,
            c.PreferredResolution,
            c.Language ?? string.Empty,
            c.PreferStreamingSizes,
            c.Min4KSeeders,
            c.MinSeeders,
            List(c.AllowedResolutions),
            List(c.AllowedReleaseTypes),
            (c.RequiredKeywords ?? string.Empty).Trim().ToLowerInvariant(),
            (c.ExcludedKeywords ?? string.Empty).Trim().ToLowerInvariant(),
            c.MinSizeGb,
            c.MaxSizeGb,
            c.EpisodeMinSizeGb,
            c.EpisodeMaxSizeGb,
            c.SeasonMinSizeGb,
            c.SeasonMaxSizeGb);
    }

    public static List<ReleaseCandidate> Rank(IEnumerable<ReleaseCandidate> releases, MediaRequest? request)
    {
        var c = Plugin.Instance!.Configuration;
        var excluded = SplitWords(c.ExcludedKeywords);
        var required = SplitWords(c.RequiredKeywords);
        var resolutions = c.AllowedResolutions ?? [];
        var types = new HashSet<string>(c.AllowedReleaseTypes ?? [], StringComparer.OrdinalIgnoreCase);
        var pref = c.PreferredResolution > 0 ? c.PreferredResolution : 1080;
        var english = string.IsNullOrWhiteSpace(c.Language) || c.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase);

        var list = new List<ReleaseCandidate>();
        foreach (var r in releases)
        {
            r.Title = CleanTitle(r.Title);
            if (!string.IsNullOrEmpty(r.FullTitle))
            {
                r.FullTitle = CleanTitle(r.FullTitle);
            }

            // Judged by the fullest name known (another site may not have cut it short).
            var name = r.DisplayTitle;
            r.Resolution = ParseResolution(name);
            var type = DetectReleaseType(name);
            if ((r.Seeders >= 0 && r.Seeders < c.MinSeeders) // -1 = unknown (e.g. web-seeded), don't filter
                || (r.Resolution > 0 && !resolutions.Contains(r.Resolution))
                || (type is not null && !types.Contains(type))
                || excluded.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))
                || !required.All(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (request?.Kind == MediaKind.Episode)
            {
                var match = MatchEpisodeTitle(name, request.Season, request.Episode);
                if (match == EpisodeMatch.Wrong)
                {
                    continue;
                }

                r.IsSeasonPack = match == EpisodeMatch.Pack;

                // Some packs number a season from zero ("S1E0-23 of 24", files s01e00..s01e23):
                // TMDB's episode N is file E(N-1) there.
                r.EpisodeOffset = ZeroBasedEpisodes().IsMatch(name) ? -1 : 0;
            }

            if (request is not null && !SizeAllowed(r, request, c))
            {
                continue;
            }

            list.Add(r);
        }

        // A search for one title also returns similarly named ones (e.g. "Supernatural Academy" for "Supernatural").
        // When any release matches a known name of the title, keep only those; if none match (a different naming
        // convention), keep the list as before rather than losing every release.
        if (request is not null)
        {
            var titled = list.Where(r => MatchesTitle(r.DisplayTitle, request)).ToList();
            if (titled.Count > 0)
            {
                list = titled;
            }
        }

        return list
            .OrderBy(r => r.IsSeasonPack)
            .ThenBy(r => english && IsForeignLanguage(r.DisplayTitle) ? 1 : 0)
            .ThenBy(r => Weak4K(r, c.Min4KSeeders) ? Math.Max(ResolutionTier(r.Resolution, pref), ResolutionTier(1080, pref) + 0.00001) : ResolutionTier(r.Resolution, pref))
            .ThenBy(r => c.PreferStreamingSizes && !StreamingFriendly(r, request) ? 1 : 0)
            .ThenByDescending(RankingSeeders)
            .ToList();
    }

    /// <summary>
    /// Whether a release is a sensible size to stream: within a soft size cap for its resolution and well seeded.
    /// Huge remuxes (20 GB+) are slow to start over a torrent, so a well-seeded, reasonably sized encode ranks
    /// above them at the same resolution. They stay in the list; they're just not tried first.
    /// </summary>
    public static bool StreamingFriendly(ReleaseCandidate r, MediaRequest? request)
    {
        if (r.Size <= 0 || r.IsSeasonPack)
        {
            return true; // unknown size, or a pack whose size isn't the episode's
        }

        var seeded = r.Seeders < 0 || RankingSeeders(r) >= 10;
        return seeded && r.Size <= SoftCapGb(r.Resolution, request?.Kind == MediaKind.Episode) * (1L << 30);
    }

    /// <summary>Soft size caps (GB) used by <see cref="StreamingFriendly"/>.</summary>
    public static double SoftCapGb(int resolution, bool episode) => (resolution, episode) switch
    {
        (2160, false) => 15,
        (1440, false) => 12,
        (1080, false) => 8,
        (720, false) => 4,
        (0, false) => 8,
        (_, false) => 2,
        (2160, true) => 6,
        (1440, true) => 4,
        (1080, true) => 3,
        (720, true) => 1.5,
        (0, true) => 3,
        _ => 1
    };

    /// <summary>Whether a release's name starts with one of the requested title's known names.</summary>
    public static bool MatchesTitle(string releaseName, MediaRequest request)
    {
        var titles = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            titles.Add(request.Title);
        }

        titles.AddRange(request.OtherTitles.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (titles.Count == 0)
        {
            return true;
        }

        var prefixes = ReleaseTitlePrefixes(releaseName);
        if (prefixes.Count == 0)
        {
            return true; // the name holds no recognisable title part to judge by
        }

        foreach (var title in titles)
        {
            var tokens = NormalizeTitleTokens(title);
            if (tokens.Count == 0)
            {
                continue;
            }

            if (prefixes.Any(prefix => TitleTokensEqual(tokens, prefix)))
            {
                return true;
            }
        }

        return false;
    }

    private static List<List<string>> ReleaseTitlePrefixes(string releaseName)
    {
        var result = new List<List<string>>();
        foreach (var rawSegment in releaseName.Split('/', '|'))
        {
            var segment = rawSegment;
            var cut = segment.IndexOfAny(['[', '(', '{']);
            if (cut >= 0)
            {
                segment = segment[..cut];
            }

            var tokens = new List<string>();
            foreach (var token in TitleTokens(segment))
            {
                if (IsReleaseMarker(token))
                {
                    break;
                }

                tokens.Add(token);
            }

            TrimLeadingArticle(tokens);
            if (tokens.Count > 0 && !result.Any(existing => existing.SequenceEqual(tokens)))
            {
                result.Add(tokens);
            }
        }

        return result;
    }

    private static List<string> NormalizeTitleTokens(string title)
    {
        var tokens = TitleTokens(title);
        TrimLeadingArticle(tokens);
        return tokens;
    }

    private static List<string> TitleTokens(string text)
    {
        var tokens = new List<string>();
        foreach (Match m in TitleWord().Matches(text))
        {
            var token = m.Value.ToLowerInvariant().Replace('ё', 'е');
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    private static void TrimLeadingArticle(List<string> tokens)
    {
        if (tokens.Count > 0 && tokens[0] is "the" or "a" or "an")
        {
            tokens.RemoveAt(0);
        }
    }

    private static bool TitleTokensEqual(List<string> title, List<string> prefix)
    {
        var length = prefix.Count;
        while (length > title.Count && IsYearToken(prefix[length - 1]))
        {
            length--;
        }

        if (length != title.Count)
        {
            return false;
        }

        for (var i = 0; i < title.Count; i++)
        {
            if (!string.Equals(title[i], prefix[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsYearToken(string token) =>
        token.Length == 4 && token.All(char.IsAsciiDigit) && token[0] is '1' or '2';

    private static bool IsReleaseMarker(string token) =>
        SeasonEpisode().IsMatch(token)
        || ResolutionToken().IsMatch(token)
        || ReleaseMarkers.Contains(token);

    private static readonly HashSet<string> ReleaseMarkers = new(StringComparer.Ordinal)
    {
        "season", "сезон", "web", "webdl", "webrip", "hdrip", "bdrip", "brrip", "bluray", "blu", "ray",
        "bdremux", "remux", "dvdrip", "dvdscr", "dvd", "hdtv", "hdcam", "camrip", "cam", "ts", "tc",
        "x264", "x265", "h264", "h265", "hevc", "avc", "aac", "ac3", "dts", "dual", "dub", "mvo", "avo",
        "hd", "4k", "uhd", "hdr", "rip", "sdr", "proper", "repack", "extended", "unrated"
    };

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex TitleWord();

    [GeneratedRegex(@"^(s\d+(e\d+)?|season\d*|сезон\d*|\d+x\d+)$", RegexOptions.Compiled)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"^((2160|1440|1080|720|576|480|360|240)[pi]?)$", RegexOptions.Compiled)]
    private static partial Regex ResolutionToken();

    /// <summary>Returns the release type id (see <see cref="ReleaseTypes"/>), or null if it can't be told.</summary>
    /// <summary>
    /// A release tagged with another language (an Italian or French dub, multi-language releases that default to it).
    /// For an English library these rank after untagged releases: their default audio or forced subtitles are often
    /// not English.
    /// </summary>
    public static bool IsForeignLanguage(string title) => ForeignLanguage().IsMatch(title);

    [GeneratedRegex(@"(?<![A-Za-z])(ITA|ITALIAN|FRENCH|TRUEFRENCH|VFF|VFQ|VFI|VOSTFR|GER|GERMAN|DEUTSCH|SPA|SPANISH|ESP|CASTELLANO|LATINO|RUS|RUSSIAN|HINDI|TAMIL|TELUGU|DUBLADO|TURKISH|ARABIC|POLISH|NORDIC)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex ForeignLanguage();

    /// <summary>Removes junk some sites put into names (e.g. "Some###@ Film###@ Title###@ ...") and extra spaces.</summary>
    public static string CleanTitle(string title)
    {
        if (string.IsNullOrEmpty(title))
        {
            return title;
        }

        var cleaned = JunkMarks().Replace(title, string.Empty);
        return MultiSpace().Replace(cleaned, " ").Trim();
    }

    [GeneratedRegex(@"#{2,}@*|#+@+|@{2,}")]
    private static partial Regex JunkMarks();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();

    public static string? DetectReleaseType(string title)
    {
        foreach (var (id, _, pattern) in ReleaseTypes)
        {
            if (pattern.IsMatch(title))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>True if the name states a resolution (2160p, 1080p, 720p, 480p, ...), not only a source or codec.</summary>
    public static bool StatesResolution(string title) =>
        Res2160().IsMatch(title) || Res1440().IsMatch(title) || title.Contains("1080", StringComparison.Ordinal)
        || title.Contains("720p", StringComparison.OrdinalIgnoreCase) || ResSd().IsMatch(title) || ResLow().IsMatch(title);

    public static int ParseResolution(string title)
    {
        if (Res2160().IsMatch(title))
        {
            return 2160;
        }

        if (Res1440().IsMatch(title))
        {
            return 1440;
        }

        if (title.Contains("1080", StringComparison.Ordinal))
        {
            return 1080;
        }

        if (title.Contains("720p", StringComparison.OrdinalIgnoreCase))
        {
            return 720;
        }

        if (ResSd().IsMatch(title))
        {
            return 480;
        }

        if (ResLow().IsMatch(title))
        {
            return 240;
        }

        // Release names state HD resolutions; one that names a source or codec but no resolution is standard definition.
        return SceneSource().IsMatch(title) ? 480 : 0;
    }

    private static bool SizeAllowed(ReleaseCandidate r, MediaRequest request, Configuration.PluginConfiguration c)
    {
        if (r.Size <= 0)
        {
            return true; // unknown size
        }

        var (min, max) = request.Kind == MediaKind.Movie
            ? (c.MinSizeGb, c.MaxSizeGb)
            : r.IsSeasonPack ? (c.SeasonMinSizeGb, c.SeasonMaxSizeGb) : (c.EpisodeMinSizeGb, c.EpisodeMaxSizeGb);
        const long Gb = 1024L * 1024 * 1024;
        return r.Size >= min * Gb && (max <= 0 || r.Size <= max * Gb);
    }

    private static string[] SplitWords(string? s) =>
        (s ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Returns true when a file name or release title contains the given episode
    /// (handles S01E02, S01E01-E03, 1x02 and production codes like Futurama's 6ACV07).
    /// </summary>
    public static bool ContainsEpisode(string text, int season, int episode)
    {
        foreach (Match m in EpisodeRegex().Matches(text))
        {
            var s = int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
            var e1 = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            var e2 = m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture) : e1;
            if (s == season && episode >= e1 && episode <= e2)
            {
                return true;
            }
        }

        foreach (Match m in CrossRegex().Matches(text))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season
                && int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) == episode)
            {
                return true;
            }
        }

        // Production codes used instead of SxxEyy in some packs (Futurama: 6ACV07 = season 6, episode 7).
        foreach (Match m in ProdCodeRegex().Matches(text))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season
                && int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) == episode)
            {
                return true;
            }
        }

        // Zero-padded season+episode pairs (Futurama packs: 0601_Rebirth, 0611 - ... = season 6, episode 1 / 11).
        foreach (Match m in ZeroPaddedPairRegex().Matches(text))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season
                && int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) == episode)
            {
                return true;
            }
        }

        // Worded names: "Season 6 Episode 11", "Сезон 6, серия 11", "1 сезон 2 серия", "Серия 11".
        var seasons = AllSeasonNumbers(text);
        var wordEpisodes = WordEpisodeRanges(text);
        if (wordEpisodes.Any(r => episode >= r.First && episode <= r.Last)
            && (seasons.Count == 0 || seasons.Contains(season)))
        {
            return true;
        }

        // Season from a folder or the release name, episode as a bare number in the file name:
        // "Show/Season 6/11.mkv", "Шоу/Сезон 6/11 - Title.mkv".
        var slash = text.LastIndexOfAny(['/', '\\']);
        if (slash >= 0)
        {
            var bare = BareFileEpisodeRegex().Match(text[(slash + 1)..]);
            if (bare.Success && int.Parse(bare.Groups["e"].Value, CultureInfo.InvariantCulture) == episode
                && seasons.Contains(season))
            {
                return true;
            }
        }

        // Dot/dash/underscore separators: "1.02", "1-02", "01_02".
        foreach (Match m in DotDashEpisodeRegex().Matches(text))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season
                && int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) == episode)
            {
                return true;
            }
        }

        // Three-digit season+episode: "101" = S1E01, "611" = S6E11 (common resolutions are skipped).
        foreach (Match m in ThreeDigitEpisodeRegex().Matches(text))
        {
            if (!CommonNonEpisodeNumbers.Contains(m.Value)
                && int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season
                && int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) == episode)
            {
                return true;
            }
        }

        // Four-digit season+episode for seasons 10-15: "1101" = S11E01 (years 19xx/20xx don't match).
        foreach (Match m in FourDigitEpisodeRegex().Matches(text))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season
                && int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) == episode)
            {
                return true;
            }
        }

        return AnimeEpisode(text) == episode && AnimeSeasonMatches(text, season);
    }

    /// <summary>
    /// True when the name explicitly ties itself to the requested season/episode (SxxEyy, 1x02, 6ACV07, 0611,
    /// "Season 6", "Сезон 6", a season range, ...). A title with no season/episode notation at all (e.g. a generic
    /// "Show 1-17" collection) returns false, so a search can try the next, more precise stage.
    /// </summary>
    public static bool ExplicitlyMatchesEpisode(string title, int season, int episode)
    {
        if (ContainsEpisode(title, season, episode))
        {
            return true;
        }

        foreach (Match m in SeasonRangeRegex().Matches(title))
        {
            var a = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
            var b = int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
            if (season >= a && season <= b)
            {
                return true;
            }
        }

        foreach (Match m in SeasonRegex().Matches(title))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season)
            {
                return true;
            }
        }

        foreach (Match m in OrdinalSeasonRegex().Matches(title))
        {
            if (int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) == season)
            {
                return true;
            }
        }

        return WordSeasonNumbers(title).Contains(season);
    }

    private static readonly HashSet<string> CommonNonEpisodeNumbers = new(StringComparer.Ordinal)
    {
        "264", "265", "360", "480", "576", "720"
    };

    private static List<int> WordSeasonNumbers(string text) =>
        WordsSeasonRegex().Matches(text).Select(m => int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture)).ToList();

    private static List<(int First, int Last)> WordEpisodeRanges(string text)
    {
        var list = new List<(int First, int Last)>();
        foreach (Match m in WordsEpisodeRegex().Matches(text))
        {
            var first = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            var last = m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture) : first;
            list.Add((first, last));
        }

        return list;
    }

    private static List<int> AllSeasonNumbers(string text) =>
        WordSeasonNumbers(text)
            .Concat(SeasonRegex().Matches(text).Select(m => int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture)))
            .Concat(OrdinalSeasonRegex().Matches(text).Select(m => int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture)))
            .Distinct()
            .ToList();

    /// <summary>
    /// Anime names give the season as "S2 - 05", "Season 2 - 05" or "2nd Season - 05", or not at all (then it's the
    /// first season, or the show numbers episodes straight through).
    /// </summary>
    private static bool AnimeSeasonMatches(string text, int season)
    {
        var marked = SeasonRegex().Matches(text).Select(m => int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture))
            .Concat(OrdinalSeasonRegex().Matches(text).Select(m => int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture)))
            .ToList();
        return marked.Count == 0 ? season == 1 : marked.Contains(season);
    }

    /// <summary>Anime-style episode number ("[Group] Show - 12 (1080p)"), only when there's no SxxEyy/1x02 in the name.</summary>
    private static int? AnimeEpisode(string text)
    {
        if (EpisodeRegex().IsMatch(text) || CrossRegex().IsMatch(text))
        {
            return null;
        }

        var m = AnimeEpisodeRegex().Match(text);
        return m.Success ? int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture) : null;
    }

    private static EpisodeMatch MatchEpisodeTitle(string title, int season, int episode)
    {
        // A range of three or more episodes (e.g. "S1E0-23 of 24") is a whole-season pack, not one multi-episode file.
        foreach (Match m in EpisodeRegex().Matches(title))
        {
            var s = int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
            var e1 = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            var e2 = m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture) : e1;
            if (s == season && episode >= e1 && episode <= e2 && e2 - e1 >= 2)
            {
                return EpisodeMatch.Pack;
            }
        }

        // Worded release names: "Season 6 / Episodes 1-11", "Сезон 6. Серии 1-11", "Season 6 Episode 11".
        var wordSeasons = WordSeasonNumbers(title);
        var wordEpisodes = WordEpisodeRanges(title);
        if (wordSeasons.Count > 0 || wordEpisodes.Count > 0)
        {
            if (wordSeasons.Count > 0 && !wordSeasons.Contains(season))
            {
                return EpisodeMatch.Wrong;
            }

            if (wordEpisodes.Count > 0)
            {
                var hit = wordEpisodes.Where(r => episode >= r.First && episode <= r.Last).ToList();
                if (hit.Count == 0)
                {
                    return EpisodeMatch.Wrong;
                }

                return hit.Any(r => r.Last - r.First >= 2) ? EpisodeMatch.Pack : EpisodeMatch.Exact;
            }

            return EpisodeMatch.Pack;
        }

        if (ContainsEpisode(title, season, episode))
        {
            return EpisodeMatch.Exact;
        }

        if (EpisodeRegex().IsMatch(title) || CrossRegex().IsMatch(title))
        {
            return EpisodeMatch.Wrong; // names some other episode
        }

        if (AnimeEpisode(title) is int anime)
        {
            return anime == episode && AnimeSeasonMatches(title, season) ? EpisodeMatch.Exact : EpisodeMatch.Wrong;
        }

        var range = SeasonRangeRegex().Match(title);
        if (range.Success)
        {
            var a = int.Parse(range.Groups["a"].Value, CultureInfo.InvariantCulture);
            var b = int.Parse(range.Groups["b"].Value, CultureInfo.InvariantCulture);
            return season >= a && season <= b ? EpisodeMatch.Pack : EpisodeMatch.Wrong;
        }

        var seasons = SeasonRegex().Matches(title).Select(m => int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture)).ToList();
        if (seasons.Count > 0)
        {
            return seasons.Contains(season) ? EpisodeMatch.Pack : EpisodeMatch.Wrong;
        }

        // No season info at all: probably a "complete series" pack.
        return EpisodeMatch.Pack;
    }

    /// <summary>A 4K release with fewer seeders than the "minimum seeders for 4K" setting (unknown counts don't count).</summary>
    public static bool Weak4K(ReleaseCandidate r, int min4KSeeders) => min4KSeeders > 0 && r.Resolution >= 2160 && r.Seeders >= 0 && RankingSeeders(r) < min4KSeeders;

    /// <summary>
    /// One copy of a torrent listed by several sites: the one with a live-checked count, else the most seeders by the
    /// count ranking trusts. It takes the longest name among them (some sites cut names short, losing the resolution).
    /// </summary>
    public static ReleaseCandidate KeepOne(IEnumerable<ReleaseCandidate> copies)
    {
        var all = copies.ToList();
        var kept = all.OrderByDescending(r => r.LiveSeeders).ThenByDescending(RankingSeeders).First();
        var longest = all.OrderByDescending(r => r.Title?.Length ?? 0).First().Title;
        if (!string.IsNullOrEmpty(longest) && longest.Length > (kept.Title?.Length ?? 0))
        {
            // Kept as a second name (the release keeps its own: remembered picks are found by it).
            kept.FullTitle = longest;
        }

        return kept;
    }

    /// <summary>
    /// How much a source's stale count is trusted until it's checked live. Measured on such listings: most were 4x or
    /// more too high, episodes typically 10-50x; the live check replaces the guess within seconds.
    /// </summary>
    private const int StaleCountDivisor = 10;

    /// <summary>
    /// The seeder count ranking goes by: the live count once checked, else the listed one, divided by
    /// <see cref="StaleCountDivisor"/> for sources whose counts run high.
    /// </summary>
    public static int RankingSeeders(ReleaseCandidate r) => r.StaleCounts && !r.LiveSeeders && r.Seeders > 0 ? r.Seeders / StaleCountDivisor : r.Seeders;

    private static double ResolutionTier(int res, int pref)
    {
        if (res == pref)
        {
            return 0;
        }

        if (res > 0 && res < pref)
        {
            return 1 + ((pref - res) / 10000.0);
        }

        return res == 0 ? 2 : 3 + ((res - pref) / 10000.0);
    }

    [GeneratedRegex(@"\b(2160p|4k|uhd)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Res2160();

    [GeneratedRegex(@"\b(1440p|2k)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Res1440();

    [GeneratedRegex(@"\b(480p|576p|dvdrip|sdtv|xvid)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ResSd();

    [GeneratedRegex(@"\b(240p|360p)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ResLow();

    [GeneratedRegex(@"\b(web|web-?dl|web-?rip|hdtv|pdtv|dsr|bdrip|brrip|dvd|dvdscr|x264|x265|h264|h 264|h\.264|hevc|divx)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SceneSource();

    [GeneratedRegex(@"S(?<s>\d{1,2})[ ._-]*E(?:P)?[ ._-]?(?<e>\d{1,3})(?:[-E]+(?<e2>\d{1,3}))?", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(?<s>\d{1,2})\s*[xх×]\s*(?<e>\d{1,3})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex CrossRegex();

    [GeneratedRegex(@"(?<![A-Za-z\d])(?<s>\d{1,2})ACV(?<e>\d{1,3})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex ProdCodeRegex();

    [GeneratedRegex(@"(?<![\dA-Za-z])0(?<s>[1-9])(?<e>\d{2})(?!\d)")]
    private static partial Regex ZeroPaddedPairRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(?<s>\d{1,2})[._-](?<e>\d{2,3})(?!\d)")]
    private static partial Regex DotDashEpisodeRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(?<s>[1-9])(?<e>\d{2})(?![\p{L}\d])")]
    private static partial Regex ThreeDigitEpisodeRegex();

    [GeneratedRegex(@"(?<![\p{L}\d])(?<s>1[0-5])(?<e>\d{2})(?![\p{L}\d])")]
    private static partial Regex FourDigitEpisodeRegex();

    [GeneratedRegex(@"(?:(?<!\p{L})(?:Season|Series|Сезон)\s*[:._-]?\s*(?<s>\d{1,2})|(?<![\d\p{L}])(?<s>\d{1,2})\s*-?\s*[йя]?\s*(?:Season|Сезон)(?!\p{L}))", RegexOptions.IgnoreCase)]
    private static partial Regex WordsSeasonRegex();

    [GeneratedRegex(@"(?:(?<!\p{L})(?:Episodes|Episode|Ep\.?|Эпизод|Серия|Серии)\s*[:._-]?\s*(?<e>\d{1,3})(?:\s*[-–]\s*(?:Episode|Ep\.?|E|Серия|Серии)?\s*(?<e2>\d{1,3}))?|(?<![\d\p{L}])(?<e>\d{1,3})\s*(?:-?[йя]\s*)?(?:Серия|Серии|Эпизод)(?!\p{L}))", RegexOptions.IgnoreCase)]
    private static partial Regex WordsEpisodeRegex();

    [GeneratedRegex(@"^(?<e>\d{1,3})(?=$|[\s._\-\[\(])")]
    private static partial Regex BareFileEpisodeRegex();

    [GeneratedRegex(@"\s-\s(?<e>\d{1,3})(?:v\d)?(?=\s|\[|\(|\.|$)")]
    private static partial Regex AnimeEpisodeRegex();

    [GeneratedRegex(@"\bS(?<a>\d{1,2})\s*-\s*S?(?<b>\d{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonRangeRegex();

    [GeneratedRegex(@"(?:\bS(?<s>\d{1,2})\b|\bSeason[ ._]?(?<s>\d{1,2})\b)", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonRegex();

    [GeneratedRegex(@"\bS\d{1,2}[ ._-]?E0+\s*[-–]\s*E?\d+", RegexOptions.IgnoreCase)]
    private static partial Regex ZeroBasedEpisodes();

    [GeneratedRegex(@"\b(?<s>\d{1,2})(?:st|nd|rd|th)[ ._]Season\b", RegexOptions.IgnoreCase)]
    private static partial Regex OrdinalSeasonRegex();

    private enum EpisodeMatch
    {
        Exact,
        Pack,
        Wrong
    }
}
