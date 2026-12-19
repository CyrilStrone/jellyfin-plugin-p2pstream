using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.P2PStream.Catalog;
using Jellyfin.Plugin.P2PStream.Providers;
using Jellyfin.Plugin.P2PStream.Torrent;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PStream.Api;

/// <summary>
/// Streaming endpoints (used by .strm files and protected by the stream token, because ffmpeg and
/// players fetch them without a Jellyfin login) and admin endpoints for the config page.
/// </summary>
[ApiController]
[Route("P2PStream")]
public class P2PStreamController : ControllerBase
{
    private const string AdminPolicy = "RequiresElevation";
    private const int BufferSize = 256 * 1024;

    private readonly TorrentEngine _engine;
    private readonly StreamResolver _resolver;
    private readonly TorznabClient _torznab;
    private readonly SourceHub _sources;
    private readonly SearchImporter _importer;
    private readonly TmdbClient _tmdb;
    private readonly ResolutionCache _cache;
    private readonly CatalogBuilder _catalog;
    private readonly LibrarySetup _libraries;
    private readonly StreamUrlBuilder _urls;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<P2PStreamController> _logger;

    public P2PStreamController(
        TorrentEngine engine,
        StreamResolver resolver,
        TorznabClient torznab,
        SourceHub sources,
        SearchImporter importer,
        TmdbClient tmdb,
        ResolutionCache cache,
        CatalogBuilder catalog,
        LibrarySetup libraries,
        StreamUrlBuilder urls,
        ITaskManager taskManager,
        JellyfinSpace jellyfinSpace,
        ILogger<P2PStreamController> logger)
    {
        _jellyfinSpace = jellyfinSpace;
        _engine = engine;
        _resolver = resolver;
        _torznab = torznab;
        _sources = sources;
        _importer = importer;
        _tmdb = tmdb;
        _cache = cache;
        _catalog = catalog;
        _libraries = libraries;
        _urls = urls;
        _taskManager = taskManager;
        _logger = logger;
    }

    // ------------------------------------------------------------------ streaming

    [HttpGet("play/{token}/movie/{tmdbId:int}")]
    [HttpHead("play/{token}/movie/{tmdbId:int}")]
    [AllowAnonymous]
    public Task<IActionResult> PlayMovie(string token, int tmdbId, [FromQuery] string? release = null, [FromQuery] bool probe = false)
        => PlayAsync(token, new MediaRequest { Kind = MediaKind.Movie, TmdbId = tmdbId }, release, probe);

    [HttpGet("play/{token}/imdb/{imdbId}")]
    [HttpHead("play/{token}/imdb/{imdbId}")]
    [AllowAnonymous]
    public Task<IActionResult> PlayImdb(string token, string imdbId, [FromQuery] string? release = null, [FromQuery] bool probe = false)
        => PlayAsync(token, new MediaRequest { Kind = MediaKind.Movie, ImdbId = imdbId }, release, probe);

    [HttpGet("play/{token}/tv/{tmdbId:int}/{season:int}/{episode:int}")]
    [HttpHead("play/{token}/tv/{tmdbId:int}/{season:int}/{episode:int}")]
    [AllowAnonymous]
    public Task<IActionResult> PlayEpisode(string token, int tmdbId, int season, int episode, [FromQuery] string? release = null, [FromQuery] bool probe = false)
        => PlayAsync(token, new MediaRequest { Kind = MediaKind.Episode, TmdbId = tmdbId, Season = season, Episode = episode }, release, probe);

    [HttpGet("stream/{token}/{infoHash}/{fileIndex:int}")]
    [HttpHead("stream/{token}/{infoHash}/{fileIndex:int}")]
    [AllowAnonymous]
    public async Task<IActionResult> StreamFile(string token, string infoHash, int fileIndex)
    {
        if (!TokenValid(token))
        {
            return NotFound();
        }

        TorrentSession? session;
        try
        {
            session = await _engine.GetOrRestoreAsync(infoHash, HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }

        if (session is null || fileIndex < 0 || fileIndex >= session.Manager.Files.Count)
        {
            return NotFound();
        }

        session.MarkPlayed(session.InfoHash, session.Manager.Files[fileIndex]); // kept while its item plays or is paused
        await ServeAsync(session, fileIndex, playback: true).ConfigureAwait(false);
        return new EmptyResult();
    }

    // ------------------------------------------------------------------ admin

    [HttpGet("Status")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> GetStatus()
    {
        var torrents = _engine.GetStatus();
        foreach (var t in torrents)
        {
            foreach (var f in t.Files.Where(f => f.IsVideo))
            {
                f.StreamUrl = _urls.File(t.InfoHash, f.Index, Request);
            }
        }

        return new
        {
            Torrents = torrents,
            Network = new { Mode = Torrent.NetworkGuard.State.Mode.ToString(), Torrent.NetworkGuard.State.Ok, Torrent.NetworkGuard.State.Message },
            Dht = _engine.DhtStatus,
            DiskMb = _engine.TotalDiskBytes >> 20,
            BaseUrl = _urls.BaseUrl(Request),
            CatalogPath = Plugin.Instance!.CatalogPath,
            DownloadPath = Plugin.Instance.DownloadPath
        };
    }

    [HttpPost("Torrents")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<TorrentStatus>> AddTorrent([FromBody] AddTorrentRequest body)
    {
        if (string.IsNullOrWhiteSpace(body.Uri))
        {
            return BadRequest("A magnet link or .torrent URL is required");
        }

        try
        {
            var uri = body.Uri.Trim();
            var source = uri.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
                ? TorrentSource.FromMagnet(uri)
                : await _torznab.ToSourceAsync(new ReleaseCandidate { Title = uri, DownloadUrl = uri }, HttpContext.RequestAborted, trustedLink: true).ConfigureAwait(false);
            await _engine.AddAsync(source, HttpContext.RequestAborted).ConfigureAwait(false);
            var status = _engine.GetStatus().First(s => s.InfoHash == source.InfoHash);
            foreach (var f in status.Files.Where(f => f.IsVideo))
            {
                f.StreamUrl = _urls.File(status.InfoHash, f.Index, Request);
            }

            return status;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    [HttpDelete("Torrents/{infoHash}")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<IActionResult> RemoveTorrent(string infoHash, [FromQuery] bool deleteData = true)
        => await _engine.RemoveAsync(infoHash, deleteData).ConfigureAwait(false) ? NoContent() : NotFound();

    [HttpPost("Torrents/{infoHash}/Files/{fileIndex:int}/Strm")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> CreateStrm(string infoHash, int fileIndex)
    {
        var session = await _engine.GetOrRestoreAsync(infoHash, HttpContext.RequestAborted).ConfigureAwait(false);
        if (session is null || fileIndex < 0 || fileIndex >= session.Manager.Files.Count)
        {
            return NotFound();
        }

        return new { Path = _catalog.WriteManualStrm(session.Manager, session.InfoHash, fileIndex) };
    }

    /// <summary>
    /// Makes a new stream token (all links are rewritten to it). The old one keeps working for 10 minutes for whatever is
    /// playing, unless <paramref name="revokeOld"/> stops it at once. Done here, not by saving the settings page, so an
    /// older settings page can't put an old token back.
    /// </summary>
    [HttpPost("Token/Rotate")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> RotateToken([FromQuery] bool revokeOld = false)
    {
        var plugin = Plugin.Instance!;
        plugin.Configuration.StreamToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        // UpdateConfiguration (not SaveConfiguration, which only writes the file) raises ConfigurationChanged: links are
        // rewritten and the old token gets its grace time.
        plugin.UpdateConfiguration(plugin.Configuration);
        if (revokeOld)
        {
            Catalog.StrmUrlUpdater.RevokePrevious();
        }

        _logger.LogInformation(revokeOld ? "New stream token made; the old one stopped working at once" : "New stream token made; the old one works for 10 more minutes");
        return new { Last4 = plugin.Configuration.StreamToken[^4..] };
    }

    [HttpGet("Search")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> Search([FromQuery] string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest("query is required");
        }

        try
        {
            var searched = _sources.Providers.Where(p => p.Enabled && p.SupportsTextSearch).Select(p => p.TextSearchNote is null ? p.Name : $"{p.Name} ({p.TextSearchNote})").ToList();
            var notForText = _sources.Providers.Where(p => p.Enabled && !p.SupportsTextSearch).Select(p => $"{p.Name} ({p.TextSearchNote})").ToList();
            if (_torznab.HasIndexers)
            {
                searched.AddRange(Plugin.Instance!.Configuration.Indexers.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.Url)).Select(i => string.IsNullOrWhiteSpace(i.Name) ? i.Url : i.Name));
            }

            searched.AddRange(SourceHub.EnabledFeeds.Select(f => string.IsNullOrWhiteSpace(f.Name) ? new Uri(f.Url.Replace("{query}", "x", StringComparison.OrdinalIgnoreCase)).Host : f.Name.Trim()));

            var results = await _sources.SearchTextAsync(query, HttpContext.RequestAborted).ConfigureAwait(false);

            // Report what each source found before filtering, so "no results" can be told apart from "all filtered out".
            return new
            {
                Searched = searched,
                NotForText = notForText,
                Found = results.GroupBy(r => r.Origin).ToDictionary(g => g.Key, g => g.Count()),
                Results = ReleaseRanker.Rank(results, null).Take(50).ToList()
            };
        }
        catch (StreamNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    [HttpGet("Sources")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> GetSources()
        => _sources.Providers.Select(p => new { p.Id, p.Name, p.Description, p.DefaultUrl, p.BaseUrl, p.Enabled }).ToList();

    /// <summary>Whether Trakt is set up and an account connected (or a sign-in is waiting for its code).</summary>
    [HttpGet("Trakt")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> GetTrakt([FromServices] TraktClient trakt)
    {
        var tokens = trakt.LoadTokens();
        var pending = trakt.Pending;
        return new
        {
            Configured = TraktClient.IsConfigured,
            HasSecret = TraktClient.ClientSecret.Length > 0,
            Connected = tokens is not null,
            tokens?.User,
            Pending = pending is null ? null : new { pending.UserCode, pending.VerificationUrl, MinutesLeft = (int)Math.Ceiling((pending.Expires - DateTime.UtcNow).TotalMinutes) },
            Error = trakt.LastError
        };
    }

    /// <summary>Starts connecting a Trakt account: returns the code to enter at trakt.tv/activate.</summary>
    [HttpPost("Trakt/Connect")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> ConnectTrakt([FromServices] TraktClient trakt)
    {
        try
        {
            var login = await trakt.StartLoginAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            return new { login.UserCode, login.VerificationUrl };
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    [HttpPost("Trakt/Disconnect")]
    [Authorize(Policy = AdminPolicy)]
    public IActionResult DisconnectTrakt([FromServices] TraktClient trakt)
    {
        trakt.Disconnect();
        return NoContent();
    }

    /// <summary>Known devices, for the per-device limits table.</summary>
    [HttpGet("Devices")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> GetDevices([FromServices] MediaBrowser.Controller.Devices.IDeviceManager devices)
    {
        var list = devices.GetDevicesForUser(null).Items
            .Select(d => new { Name = string.IsNullOrWhiteSpace(d.CustomName) ? d.Name : d.CustomName, App = d.AppName, d.LastUserName, d.DateLastActivity })
            .OrderByDescending(d => d.DateLastActivity)
            .ToList();
        return list;
    }

    /// <summary>
    /// The Privacy test, in plain words: what address the internet sees for your server, for torrents and for searches,
    /// and whether the proxy works for each. Each row has a short verdict (Summary) and an explanation (Detail).
    /// </summary>
    [HttpPost("Network/Test")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> TestNetwork()
    {
        var ct = HttpContext.RequestAborted;
        var c = Plugin.Instance!.Configuration;
        var state = await Torrent.NetworkGuard.RefreshAsync(ct).ConfigureAwait(false);
        var mode = state.Mode;
        var rows = new List<object>();
        void Add(string name, bool? ok, string summary, string detail = "") => rows.Add(new { Name = name, Ok = ok, Summary = summary, Detail = detail });

        static async Task<string?> WhatIsMyIp(HttpClient client, CancellationToken token)
        {
            // Cloudflare's trace page: plain text with an "ip=" line.
            var text = await client.GetStringAsync(new Uri("https://1.1.1.1/cdn-cgi/trace"), token).ConfigureAwait(false);
            return text.Split('\n').FirstOrDefault(l => l.StartsWith("ip=", StringComparison.Ordinal))?[3..].Trim();
        }

        async Task<(string? Ip, string? Error)> Try(HttpClient client)
        {
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(15));
                return (await WhatIsMyIp(client, t.Token).ConfigureAwait(false), null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return (null, ex.GetBaseException().Message);
            }
        }

        // The proxy first: the torrent and search verdicts depend on it.
        Torrent.NetworkGuard.ProxyTestResult? proxyTest = null;
        Uri? proxyUri = null;
        var proxySet = !string.IsNullOrWhiteSpace(c.ProxyUrl);
        var proxyForTorrents = mode == Torrent.NetworkMode.Proxy;
        var proxyForSearches = c.SearchesFollowTorrentTraffic && mode == Torrent.NetworkMode.Proxy;
        if (proxySet && Torrent.NetworkGuard.TryParseProxy(c.ProxyUrl, out var parsed, out _))
        {
            proxyUri = parsed;
            proxyTest = await Torrent.NetworkGuard.TestProxyAsync(parsed, WhatIsMyIp, ct).ConfigureAwait(false);
        }

        // 1. Your own address.
        using var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var (directIp, directError) = await Try(plain).ConfigureAwait(false);
        Add("Your address", directIp is not null, directIp ?? "Couldn't check", directIp is null ? directError ?? string.Empty : "What sites and peers see when nothing hides it.");

        // 2. Torrents.
        if (!state.Ok)
        {
            Add("Torrents", false, "Stopped", state.Message.Replace("Blocked: ", string.Empty, StringComparison.Ordinal));
        }
        else
        {
            using var guarded = Torrent.NetworkGuard.CreateHttpClient(timeout: TimeSpan.FromSeconds(15));
            var (ip, error) = await Try(guarded).ConfigureAwait(false);
            var via = mode == Torrent.NetworkMode.Proxy ? "the proxy" : "the VPN";
            if (mode == Torrent.NetworkMode.Direct)
            {
                Add("Torrents", null, "Not hidden", "Peers see your address. To hide it, choose a VPN or the proxy under Torrent traffic.");
            }
            else if (ip is null)
            {
                Add("Torrents", false, "Not working", $"Can't connect through {via} ({error}).");
            }
            else if (ip == directIp)
            {
                Add("Torrents", false, "Not hidden", $"Torrent traffic still leaves from your own address ({ip}), so {via} isn't hiding it.");
            }
            else if (proxyForTorrents && proxyTest is { Trackers: false })
            {
                Add("Torrents", false, "Hidden, but won't work", $"Peers would see {ip}, but this proxy blocks torrent trackers, so no peers are found. Use a VPN for torrent traffic instead.");
            }
            else
            {
                Add("Torrents", true, "Hidden", $"A test connection made the way torrents connect came from {ip}, not your address.");
                if (mode == Torrent.NetworkMode.Interface)
                {
                    await AddIncomingRowAsync(ip, Add, ct).ConfigureAwait(false);
                }
            }
        }

        // 3. Searches and TMDB, through the client they really use.
        var (searchIp, searchError) = await Try(Providers.HttpClients.Default).ConfigureAwait(false);
        var route = c.SearchesFollowTorrentTraffic && mode == Torrent.NetworkMode.Interface ? "through the VPN" : proxyForSearches ? "through the proxy" : "directly";
        if (searchIp is null)
        {
            Add("Searches", false, "Not working", $"Searches go {route} and fail ({searchError}). Finding and playing titles won't work until this is fixed.");
        }
        else
        {
            Add("Searches", true, "Working", $"Searches and TMDB lookups go {route}" + (searchIp == directIp ? "." : $"; sites see {searchIp}."));
        }

        // 4. The proxy, if an address is set.
        if (proxySet)
        {
            var uses = new List<string>();
            if (proxyForSearches)
            {
                uses.Add("searches");
            }

            if (proxyForTorrents)
            {
                uses.Add("torrents");
            }

            var used = uses.Count == 0
                ? "Not used: choose \"Only through the proxy\" under Torrent traffic to use it, or clear the address."
                : "Used for " + string.Join(" and ", uses) + ".";
            if (proxyTest is null)
            {
                Add("Proxy", uses.Count == 0 ? null : false, "Address not valid", "Use socks5://host:port (best) or http://host:port. " + used);
            }
            else if (proxyTest.Problem is not null)
            {
                Add("Proxy", uses.Count == 0 ? null : false, "Not working", proxyTest.Problem + ". " + used);
            }
            else
            {
                static string Mark(bool? v) => v == true ? "✓" : "✗";
                var checks = new List<string> { "Connects ✓" };
                if (proxyTest.Login is not null)
                {
                    checks.Add("Login " + Mark(proxyTest.Login));
                }

                checks.Add("Torrent trackers " + Mark(proxyTest.Trackers));
                checks.Add(proxyTest.Udp is null ? "UDP: not supported (HTTP proxy)" : "UDP " + Mark(proxyTest.Udp));
                var list = string.Join(" · ", checks) + (proxyTest.Ip is null ? string.Empty : $" · sites see {proxyTest.Ip}");
                if (proxyTest.Trackers)
                {
                    Add("Proxy", uses.Count == 0 ? null : true, "Working", list + ". " + used);
                }
                else
                {
                    Add("Proxy", uses.Count == 0 ? null : proxyForTorrents ? false : true, "Works for websites, blocks torrents",
                        list + ". Fine for searches; for torrent traffic use a VPN instead. " + used);
                }
            }
        }

        return new { Mode = mode.ToString(), Rows = rows };
    }

    /// <summary>
    /// Port forwarding: connects from outside the VPN (over the normal connection) to the VPN's public address on the
    /// port the engine listens on. If it connects, the VPN forwards that port to us and peers can connect in.
    /// </summary>
    private async Task AddIncomingRowAsync(string vpnIp, Action<string, bool?, string, string> add, CancellationToken ct)
    {
        var forwarded = _engine.ForwardedPort;
        var port = forwarded ?? Plugin.Instance!.Configuration.ListenPort;
        string error;
        if (System.Net.IPAddress.TryParse(vpnIp, out var address))
        {
            // The engine only listens while a torrent runs. If the port is free, listen on it ourselves for the test.
            System.Net.Sockets.Socket? standIn = null;
            try
            {
                standIn = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                Torrent.NetworkGuard.BindToInterface(standIn, Torrent.NetworkGuard.State, System.Net.Sockets.AddressFamily.InterNetwork, port);
                standIn.Listen(4);
            }
            catch (Exception)
            {
                standIn?.Dispose(); // in use: the engine is listening on it
                standIn = null;
            }

            using var standInLease = standIn;
            try
            {
                using var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(8));
                await socket.ConnectAsync(new System.Net.IPEndPoint(address, port), t.Token).ConfigureAwait(false);
                add("Port forwarding", true, "Open", $"Port {port} on {vpnIp} answered. This is checked from the server itself; some VPNs answer that differently than for peers outside.");
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                error = "no answer";
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                error = ex.Message;
            }
        }
        else
        {
            error = "the VPN's address wasn't recognized";
        }

        if (forwarded is null)
        {
            var file = Plugin.Instance!.Configuration.ListenPortFile;
            add("Port forwarding", null, "Not set up", string.IsNullOrWhiteSpace(file)
                ? $"Peers can't connect in (port {port}: {error}), so only connections we make work, which is slower. If your VPN forwards a port, set the forwarded port file in the VPN box."
                : $"The forwarded port file can't be used ({_engine.ListenPortFileStatus}). Peers can't connect in, which is slower.");
        }
        else
        {
            add("Port forwarding", false, "Closed", $"Nothing answers on port {port} at {vpnIp} from outside ({error}). Check that the VPN's port forwarding is running and the port file is current.");
        }
    }

    /// <summary>How torrent traffic leaves the server right now, and the network interfaces to choose from.</summary>
    [HttpGet("Network")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> GetNetwork()
    {
        var state = await Torrent.NetworkGuard.RefreshAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return new
        {
            Mode = state.Mode.ToString(),
            state.Ok,
            state.Message,
            DeviceBinding = Torrent.NetworkGuard.DeviceBindingWorks,
            IsLinux = OperatingSystem.IsLinux(),
            Interfaces = Torrent.NetworkGuard.ListInterfaces(),
            _engine.ListenPortFileStatus,
            ListeningOn = _engine.ForwardedPort ?? Plugin.Instance!.Configuration.ListenPort,
            DiskMb = _engine.TotalDiskBytes >> 20,
            DownloadFolderMb = FolderBytes(Plugin.Instance!.DownloadPath) >> 20,
            DownloadFolder = Plugin.Instance.DownloadPath,
            Storage = new[]
            {
                new { Name = "Torrent data", Mb = FolderBytes(Plugin.Instance.DownloadPath) >> 20, Note = $"what's being watched; deleted {Math.Max(1, Plugin.Instance.Configuration.IdleTimeoutMinutes)} minutes after, and kept under the limit below" },
                new { Name = "Saved torrents", Mb = FolderBytes(Path.Combine(Plugin.Instance.DataFolderPath, "torrents")) >> 20, Note = "so replays start instantly; unused for 30 days are deleted" },
                new { Name = "Engine cache", Mb = FolderBytes(Path.Combine(Plugin.Instance.DataFolderPath, "cache")) >> 20, Note = "resume data and peer lists; unused for 30 days are deleted" },
                new { Name = "Catalog files", Mb = FolderBytes(Plugin.Instance.CatalogPath) >> 20, Note = ".strm files for catalogs and search (artwork is kept by Jellyfin, not here)" }
            },
            Jellyfin = JellyfinRows(),
            Disks = DisksFor(
                ("downloads", Plugin.Instance.DownloadPath),
                ("plugin data", Plugin.Instance.DataFolderPath),
                ("catalog files", Plugin.Instance.CatalogPath))
        };
    }

    /// <summary>
    /// The disks the plugin's folders are on (each disk once, with the folders on it): total and free space. The mount
    /// that holds a folder is the one with the longest matching root, so a folder on its own mount (Linux) is right.
    /// </summary>
    private static List<object> DisksFor(params (string What, string Path)[] folders)
    {
        var found = new Dictionary<string, (DriveInfo Drive, List<string> What)>(StringComparer.Ordinal);
        foreach (var (what, path) in folders)
        {
            var drive = Torrent.DiskSpace.DriveFor(path);
            if (drive is null)
            {
                continue;
            }

            if (!found.TryGetValue(drive.RootDirectory.FullName, out var entry))
            {
                entry = (drive, new List<string>());
                found[drive.RootDirectory.FullName] = entry;
            }

            entry.What.Add(what);
        }

        return found.Values.Select(e => (object)new
        {
            TotalMb = e.Drive.TotalSize >> 20,
            FreeMb = e.Drive.AvailableFreeSpace >> 20,
            Holds = string.Join(", ", e.What)
        }).ToList();
    }

    /// <summary>Space the files in a folder take (0 if it can't be read).</summary>
    private readonly JellyfinSpace _jellyfinSpace;

    /// <summary>Jellyfin's own folders (measured in the background; empty with Measuring until the first result).</summary>
    private object JellyfinRows()
    {
        var (rows, at, measuring) = _jellyfinSpace.Get();
        return new { Rows = rows, MeasuredAt = at, Measuring = measuring };
    }

    internal static long FolderBytes(string? path)
    {
        if (!Directory.Exists(path))
        {
            return 0;
        }

        // Torrent files are sparse: created at full size, but only downloaded pieces take space. On Linux ask du for
        // the space really used; file lengths would count the whole size of every partly downloaded file.
        if (OperatingSystem.IsLinux())
        {
            try
            {
                using var du = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("du", ["-sk", path])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                });
                if (du is not null)
                {
                    var output = du.StandardOutput.ReadToEnd();
                    du.WaitForExit(10000);
                    var kb = output.Split('\t', ' ')[0];
                    if (long.TryParse(kb, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var k))
                    {
                        return k * 1024;
                    }
                }
            }
            catch (Exception)
            {
                // no du: fall back to file lengths
            }
        }

        try
        {
            return new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Sum(f => f.Length);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Compares the sources' listed seeder counts with what public trackers report right now (a scrape, sent the same
    /// way as torrent traffic). Searches <paramref name="query"/> like the test search, and/or scrapes <paramref name="hashes"/>
    /// (comma-separated info hashes).
    /// </summary>
    [HttpGet("Sources/Scrape")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> ScrapeCompare([FromQuery] string? query, [FromQuery] string? hashes)
    {
        var releases = string.IsNullOrWhiteSpace(query)
            ? []
            : await _sources.SearchTextAsync(query, HttpContext.RequestAborted).ConfigureAwait(false);
        var wanted = releases.Where(r => !string.IsNullOrEmpty(r.InfoHash)).Select(r => r.InfoHash!)
            .Concat((hashes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        var sw = Stopwatch.StartNew();
        var scraped = await Torrent.TrackerScrape.ScrapeAsync(wanted, TimeSpan.FromSeconds(15), HttpContext.RequestAborted).ConfigureAwait(false);
        return new
        {
            Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            WithoutHash = releases.Count(r => string.IsNullOrEmpty(r.InfoHash)),
            Rows = releases.Select(r => new
                {
                    r.Title,
                    r.Origin,
                    Listed = r.Seeders,
                    Hash = r.InfoHash?.ToLowerInvariant(),
                    Scraped = r.InfoHash is { } h && scraped.TryGetValue(h.ToLowerInvariant(), out var x) ? x : null
                })
                .Concat((hashes ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(h => new
                {
                    Title = "(hash)",
                    Origin = "-",
                    Listed = -1,
                    Hash = (string?)h.ToLowerInvariant(),
                    Scraped = scraped.TryGetValue(h.ToLowerInvariant(), out var y) ? y : null
                }))
        };
    }

    [HttpGet("Sources/Health")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> GetSourceHealth([FromServices] SourceHealth health)
        => health.All.ToDictionary(kv => kv.Key, kv => (object)new
        {
            kv.Value.Ok,
            kv.Value.Count,
            kv.Value.Message,
            MinutesAgo = (int)(DateTime.UtcNow - kv.Value.At).TotalMinutes,
            kv.Value.Milliseconds
        });

    [HttpGet("Tmdb/Search")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> SearchTmdb([FromQuery] string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest("query is required");
        }

        if (!_tmdb.IsConfigured)
        {
            return Problem("Add a TMDB API key first", statusCode: StatusCodes.Status400BadRequest);
        }

        var results = await _tmdb.SearchAsync(query, HttpContext.RequestAborted).ConfigureAwait(false);
        return results.Select(r => new
        {
            r.Id,
            r.Title,
            r.Year,
            r.IsMovie,
            InLibrary = CatalogBuilder.FindExistingAnywhere(r.IsMovie, r.Id) is not null
        }).ToList();
    }

    [HttpPost("Catalog/Add")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> AddToCatalog([FromBody] AddTitleRequest body)
    {
        try
        {
            var dir = await _importer.AddAsync(body.TmdbId, body.IsMovie, HttpContext.RequestAborted).ConfigureAwait(false);
            return new { Path = dir };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    [HttpGet("Catalogs")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> GetCatalogs()
    {
        var trakt = HttpContext.RequestServices.GetService(typeof(TraktClient)) as TraktClient;
        var defs = await CatalogDefinitions.GetAllAsync(_tmdb, HttpContext.RequestAborted, trakt).ConfigureAwait(false);
        return new
        {
            TmdbConfigured = _tmdb.IsConfigured,
            TraktConfigured = TraktClient.IsConfigured,
            Syncing = _catalog.IsSyncing,
            CatalogPath = Plugin.Instance!.CatalogPath,
            Folders = _libraries.ListFolders(),
            SearchFolders = new[]
            {
                _libraries.Describe(CatalogBuilder.FolderFor(SearchImporter.MovieLibrary)),
                _libraries.Describe(CatalogBuilder.FolderFor(SearchImporter.ShowLibrary))
            },
            Rows = defs.Select(d =>
            {
                var e = CatalogDefinitions.Effective(d);
                var folder = _libraries.Describe(CatalogBuilder.FolderFor(e.Library));
                return new { d.Id, d.Name, d.IsMovie, d.Source, d.DefaultFolder, e.Enabled, e.Collection, e.MaxItems, Folder = folder.Name, FolderPath = folder.Path, folder.Library };
            }).ToList()
        };
    }

    [HttpPost("Folders")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<CatalogFolder> CreateFolder([FromBody] CreateFolderRequest body)
    {
        if (string.IsNullOrWhiteSpace(body.Name))
        {
            return BadRequest("A library name is required");
        }

        return _libraries.CreateFolder(body.Name.Trim());
    }

    /// <summary>Deletes a catalog folder that no library, catalog or search uses.</summary>
    [HttpDelete("Folders/{name}")]
    [Authorize(Policy = AdminPolicy)]
    public IActionResult DeleteFolder(string name)
    {
        try
        {
            _libraries.DeleteFolder(name);
            return NoContent();
        }
        catch (FileNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>
    /// "Clean up now" for the search libraries: with <paramref name="dryRun"/> lists the titles that would be removed
    /// (added by a search longer ago than the keep time, and nobody played, started or favourited them); without, removes them.
    /// </summary>
    [HttpPost("Search/Cleanup")]
    [Authorize(Policy = AdminPolicy)]
    public async Task<ActionResult<object>> CleanUpSearchLibraries([FromQuery] bool dryRun = true)
    {
        try
        {
            var titles = await _catalog.CleanUpSearchFoldersAsync(dryRun, HttpContext.RequestAborted).ConfigureAwait(false);
            if (!dryRun)
            {
                _logger.LogInformation("Search libraries cleaned up from the settings page: {Count} titles removed", titles.Count);
            }

            return new { Titles = titles, Days = Plugin.Instance!.Configuration.SearchImportDays };
        }
        catch (InvalidOperationException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    [HttpPost("Catalogs/{id}/Sync")]
    [Authorize(Policy = AdminPolicy)]
    public IActionResult SyncOneCatalog(string id)
    {
        // Runs in the background. Titles appear in the library as the sync and scan finish.
        _ = Task.Run(async () =>
        {
            try
            {
                await _catalog.SyncAsync(id, new Progress<double>(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Sync of catalog {Id} failed", id);
            }
        });
        return Accepted();
    }

    [HttpPost("Catalog/Sync")]
    [Authorize(Policy = AdminPolicy)]
    public IActionResult SyncCatalog()
    {
        _taskManager.QueueScheduledTask<CatalogSyncTask>();
        return NoContent();
    }

    [HttpPost("Cache/Clear")]
    [Authorize(Policy = AdminPolicy)]
    public ActionResult<object> ClearCache() => new { Removed = _cache.Clear() };

    // ------------------------------------------------------------------ helpers

    private static bool TokenValid(string token)
    {
        var expected = Plugin.Instance?.Configuration.StreamToken;
        return (!string.IsNullOrEmpty(expected)
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token ?? string.Empty), Encoding.UTF8.GetBytes(expected)))
            || Catalog.StrmUrlUpdater.IsRecentPreviousToken(token ?? string.Empty); // 10 minutes after a new token, for what's already playing
    }

    private static string MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".avi" => "video/x-msvideo",
        ".mov" => "video/quicktime",
        ".wmv" => "video/x-ms-wmv",
        ".ts" or ".m2ts" => "video/mp2t",
        ".mpg" or ".mpeg" => "video/mpeg",
        ".flv" => "video/x-flv",
        _ => "application/octet-stream"
    };

    private static bool TryParseRange(string header, long length, out long start, out long end)
    {
        start = 0;
        end = length - 1;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var spec = header[6..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            return false;
        }

        var a = spec[..dash].Trim();
        var b = spec[(dash + 1)..].Trim();
        if (a.Length == 0)
        {
            if (!long.TryParse(b, out var suffix) || suffix <= 0)
            {
                return false;
            }

            start = Math.Max(0, length - suffix);
        }
        else
        {
            if (!long.TryParse(a, out start))
            {
                return false;
            }

            if (b.Length > 0)
            {
                if (!long.TryParse(b, out end))
                {
                    return false;
                }

                end = Math.Min(end, length - 1);
            }
        }

        return start >= 0 && start <= end && start < length;
    }

    private async Task<IActionResult> PlayAsync(string token, MediaRequest req, string? release, bool probe = false)
    {
        if (!TokenValid(token))
        {
            return NotFound();
        }

        ResolvedStream resolved;
        try
        {
            // Jellyfin re-probes every .strm item while answering PlaybackInfo, before the app gets its Play answer.
            // If the release isn't ready yet, don't make the app wait through the whole start-up race (and time out with
            // "unable to load this item"): answer the check quickly, while the release keeps starting in the background
            // for the real playback request that comes right after.
            if (!probe && PlaybackInfoWindow.IsActive(req.Key))
            {
                var starting = _resolver.StartInBackgroundAsync(req);
                try
                {
                    resolved = await starting.WaitAsync(TimeSpan.FromSeconds(4), HttpContext.RequestAborted).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.LogInformation("Release for {Request} is still starting; ending Jellyfin's stream check so Play can proceed", req);
                    return Problem("The release is still starting; playback will continue as soon as it is ready.", statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }
            else
            {
                resolved = await _resolver.ResolveAsync(req, release, HttpContext.RequestAborted, remember: !probe).ConfigureAwait(false);
            }
        }
        catch (StreamNotFoundException ex)
        {
            _logger.LogWarning("{Message}", ex.Message);
            return Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (OperationCanceledException)
        {
            return new EmptyResult();
        }
        catch (Torrent.NetworkBlockedException ex)
        {
            _logger.LogWarning("Not playing {Request}: {Message}", req, ex.Message);
            return Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve {Request}", req);
            return Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }

        // Jellyfin's forced re-check of the stream while it answers a Play request: give it only the start.
        var checkKey = !probe && PlaybackInfoWindow.IsActive(req.Key) ? req.Key : null;
        if (!probe)
        {
            resolved.Session.MarkPlayed(req.Key, resolved.Session.Manager.Files[resolved.FileIndex]); // kept while this title plays or is paused
        }

        await ServeAsync(resolved.Session, resolved.FileIndex, checkKey, playback: !probe).ConfigureAwait(false);
        return new EmptyResult();
    }

    /// <summary>
    /// Serves a torrent file with HTTP range support. Reads block until the pieces arrive;
    /// MonoTorrent moves piece priority to wherever the stream is reading.
    /// </summary>
    /// <param name="checkKey">Set while Jellyfin answers a Play request for this title: the first read from the start of
    /// the file (Jellyfin's own stream check) is cut at <see cref="PlaybackInfoWindow.CheckBytes"/>.</param>
    /// <summary>How long Jellyfin's stream check may wait for data before it's ended.</summary>
    private static readonly TimeSpan CheckStallLimit = TimeSpan.FromSeconds(60);

    /// <param name="playback">A player watching it (counts as space still needed); false for the plugin's own track checks.</param>
    private async Task ServeAsync(TorrentSession session, int fileIndex, string? checkKey = null, bool playback = false)
    {
        var file = session.Manager.Files[fileIndex];
        var length = file.Length;
        var rangeHeader = Request.Headers.Range.ToString();

        Response.Headers.AcceptRanges = "bytes";
        Response.ContentType = MimeType(file.Path);

        long start = 0, end = length - 1;
        if (!string.IsNullOrEmpty(rangeHeader))
        {
            if (!TryParseRange(rangeHeader, length, out start, out end))
            {
                Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                Response.Headers.ContentRange = $"bytes */{length}";
                return;
            }

            Response.StatusCode = StatusCodes.Status206PartialContent;
            Response.Headers.ContentRange = $"bytes {start}-{end}/{length}";
        }
        else
        {
            Response.StatusCode = StatusCodes.Status200OK;
        }

        Response.ContentLength = end - start + 1;
        session.Touch();

        // HEAD only needs the headers. Don't open a stream, or it would take over from an active player.
        if (HttpMethods.IsHead(Request.Method))
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var aborted = HttpContext.RequestAborted;
            await using var lease = await session.OpenAsync(file, aborted, playback).ConfigureAwait(false);
            lease.Position = start;

            var remaining = end - start + 1;
            var cutAt = checkKey is not null && start == 0 && remaining > PlaybackInfoWindow.CheckBytes && PlaybackInfoWindow.TakeCheck(checkKey)
                ? remaining - PlaybackInfoWindow.CheckBytes
                : 0;
            if (cutAt > 0)
            {
                _logger.LogInformation("Giving Jellyfin's stream check the first {Mb} MB of {File}", PlaybackInfoWindow.CheckBytes >> 20, Path.GetFileName(file.Path));
            }

            // Jellyfin's stream check waits as long as it takes; through a dead torrent that's forever, and every later
            // attempt to play the title queues behind it. A capped check also gets a time limit: whatever header arrived
            // (a few KB is enough for MKV tracks) is sent, then the response ends so ffprobe answers and Play isn't held up.
            using var checkRead = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            var sinceTouch = Stopwatch.StartNew();
            var checkClock = cutAt > 0 ? Stopwatch.StartNew() : null;
            long sent = 0;
            while (remaining > cutAt)
            {
                var readToken = aborted;
                if (cutAt > 0)
                {
                    var left = PlaybackInfoWindow.CheckTimeLimit - checkClock!.Elapsed;
                    if (left <= TimeSpan.Zero)
                    {
                        _logger.LogInformation(
                            "Ending Jellyfin's stream check for {File} after {Seconds:0.0} s ({Kb} KB sent of {Want} MB) so Play isn't held up",
                            Path.GetFileName(file.Path),
                            checkClock.Elapsed.TotalSeconds,
                            sent >> 10,
                            PlaybackInfoWindow.CheckBytes >> 20);
                        break;
                    }

                    checkRead.CancelAfter(left < CheckStallLimit ? left : CheckStallLimit);
                    readToken = checkRead.Token;
                }

                int read;
                try
                {
                    read = await lease.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining - cutAt)), readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cutAt > 0 && checkRead.IsCancellationRequested && !aborted.IsCancellationRequested)
                {
                    _logger.LogInformation(
                        "Ending Jellyfin's stream check for {File} after {Seconds:0.0} s ({Kb} KB sent of {Want} MB) so Play isn't held up",
                        Path.GetFileName(file.Path),
                        checkClock!.Elapsed.TotalSeconds,
                        sent >> 10,
                        PlaybackInfoWindow.CheckBytes >> 20);
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                await Response.Body.WriteAsync(buffer.AsMemory(0, read), aborted).ConfigureAwait(false);
                remaining -= read;
                sent += read;

                if (sinceTouch.Elapsed > TimeSpan.FromSeconds(10))
                {
                    lease.Touch();
                    sinceTouch.Restart();
                }
            }

            if (remaining > 0)
            {
                HttpContext.Abort(); // ended early: close the connection rather than send a short body
            }
        }
        catch (OperationCanceledException)
        {
            // Client went away (ffprobe and ffmpeg routinely close connections early)
            HttpContext.Abort();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.LogDebug("Stream ended: {Message}", ex.Message); // torrent removed, or the connection dropped
            HttpContext.Abort();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

public sealed class AddTorrentRequest
{
    /// <summary>Gets or sets a magnet link or an http(s) URL to a .torrent file.</summary>
    public string Uri { get; set; } = string.Empty;
}

public sealed class AddTitleRequest
{
    public int TmdbId { get; set; }

    public bool IsMovie { get; set; } = true;
}

public sealed class CreateFolderRequest
{
    public string Name { get; set; } = string.Empty;
}
