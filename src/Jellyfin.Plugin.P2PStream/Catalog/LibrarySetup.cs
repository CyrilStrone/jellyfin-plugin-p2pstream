using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PStream.Catalog;

/// <summary>A catalog folder and the Jellyfin library that uses it, if any.</summary>
public sealed record CatalogFolder(string Name, string Path, string? Library, bool? IsMovie);

/// <summary>
/// Gelato-style folder handling: the plugin only creates folders under its catalog path. You add libraries yourself,
/// and the plugin reports which library (if any) each folder belongs to. It also scans just the folders it changed.
/// </summary>
public sealed class LibrarySetup
{
    private static readonly string[] NotCatalogFolders = ["Added"];

    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly IServiceProvider _services;
    private readonly ILogger<LibrarySetup> _logger;
    private readonly object _cleanupLock = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    public LibrarySetup(ILibraryManager libraryManager, IFileSystem fileSystem, IServiceProvider services, ILogger<LibrarySetup> logger)
    {
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _services = services;
        _logger = logger;
    }

    private static string Root => Plugin.Instance!.CatalogPath;

    /// <summary>Every folder under the catalog path, with the library using it.</summary>
    public List<CatalogFolder> ListFolders()
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        return Directory.GetDirectories(Root)
            .Where(d => !NotCatalogFolders.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
            .Select(Describe)
            .OrderBy(f => f.Library ?? f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Describes one folder (it doesn't have to exist yet).</summary>
    public CatalogFolder Describe(string path)
    {
        var library = _libraryManager.GetVirtualFolders().FirstOrDefault(v => v.Locations.Any(l => SamePath(l, path)));
        bool? isMovie = library?.CollectionType switch
        {
            CollectionTypeOptions.movies => true,
            CollectionTypeOptions.tvshows => false,
            _ => null
        };
        return new CatalogFolder(System.IO.Path.GetFileName(path), path, library?.Name, isMovie);
    }

    /// <summary>Creates a folder for a new library (the "New library..." dialog).</summary>
    public CatalogFolder CreateFolder(string name)
    {
        var path = CatalogBuilder.FolderFor(name);
        Directory.CreateDirectory(path);
        _logger.LogInformation("Created catalog folder {Path}", path);
        return Describe(path);
    }

    /// <summary>
    /// Deletes a catalog folder and the titles in it. Refused for a folder a Jellyfin library uses, or that an enabled
    /// catalog or Jellyfin search writes into (it would only come back on the next sync).
    /// </summary>
    public void DeleteFolder(string name)
    {
        var path = CatalogBuilder.FolderFor(name);
        if (!SamePath(Path.GetDirectoryName(path) ?? string.Empty, Root) || NotCatalogFolders.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("That isn't a catalog folder.");
        }

        if (!Directory.Exists(path))
        {
            throw new FileNotFoundException("There's no folder called " + name + ".");
        }

        if (Describe(path).Library is { } library)
        {
            throw new InvalidOperationException($"The library \"{library}\" uses this folder. Remove the folder from that library first.");
        }

        var config = Plugin.Instance!.Configuration;
        bool Same(string? folder) => !string.IsNullOrWhiteSpace(folder) && SamePath(CatalogBuilder.FolderFor(folder), path);
        if ((config.Catalogs ?? []).Any(c => c.Enabled && Same(c.Library)) || Same(config.SearchMovieLibrary) || Same(config.SearchShowLibrary))
        {
            throw new InvalidOperationException("A catalog or Jellyfin search writes into this folder. Change that first.");
        }

        Directory.Delete(path, true);
        _logger.LogInformation("Deleted catalog folder {Path}", path);
    }

    /// <summary>
    /// One-time cleanup of what 0.3.0 did before switching to Gelato-style folders: it added its folders to existing
    /// libraries (Gelato's, for example) and wrote search results into "Movies"/"Shows". Only touches the plugin's own folders.
    /// </summary>
    public void RunLegacyCleanupOnce()
    {
        var config = Plugin.Instance!.Configuration;
        if (config.LegacyLibraryCleanupDone)
        {
            return;
        }

        lock (_cleanupLock)
        {
            if (config.LegacyLibraryCleanupDone)
            {
                return;
            }

            try
            {
                foreach (var library in _libraryManager.GetVirtualFolders())
                {
                    var ours = library.Locations.Where(IsInsideCatalog).ToList();
                    if (ours.Count == 0 || ours.Count == library.Locations.Length)
                    {
                        continue; // not ours at all, or entirely ours (fine to keep)
                    }

                    foreach (var location in ours)
                    {
                        _libraryManager.RemoveMediaPath(library.Name, location);
                        _logger.LogInformation("Removed plugin folder {Folder} from library {Library} (the plugin doesn't merge into other libraries)", location, library.Name);
                    }
                }

                MoveIfUnused("Movies", SearchImporter.MovieLibrary);
                MoveIfUnused("Shows", SearchImporter.ShowLibrary);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Legacy library cleanup failed");
            }

            config.LegacyLibraryCleanupDone = true;
            Plugin.Instance.SaveConfiguration();
        }
    }

    /// <summary>Full library scan ("Scan All Libraries").</summary>
    public Task FullScanAsync(CancellationToken ct) => _libraryManager.ValidateMediaLibrary(new Progress<double>(), ct);

    /// <summary>
    /// The Jellyfin folder item for a library location. FindByPath doesn't return library roots, so this falls back to
    /// the library's own item and its physical folders.
    /// </summary>
    private Folder? FindLibraryFolder(string root)
    {
        if (_libraryManager.FindByPath(root, true) is Folder direct)
        {
            return direct;
        }

        var library = _libraryManager.GetVirtualFolders().FirstOrDefault(v => v.Locations.Any(l => SamePath(l, root)));
        if (library is null || !Guid.TryParse(library.ItemId, out var id) || _libraryManager.GetItemById(id) is not CollectionFolder collection)
        {
            return null;
        }

        return collection.GetPhysicalFolders().FirstOrDefault(f => SamePath(f.Path, root)) ?? (Folder)collection;
    }

    /// <summary>
    /// Scans only the changed title folders inside a library folder. Returns false if Jellyfin doesn't know the folder yet
    /// (the caller should then do a full scan).
    /// <paramref name="fast"/>: create the items from their names right away and fetch metadata and images in the
    /// background (used by search, where speed matters and names are all Jellyfin's search needs).
    /// </summary>
    public async Task<bool> ScanAsync(string root, IReadOnlyCollection<string> changedDirs, CancellationToken ct, bool fast = false, bool queueMetadata = true)
    {
        if (FindLibraryFolder(root) is not Folder libraryFolder)
        {
            return false;
        }

        var refreshPaths = changedDirs
            .Concat(changedDirs.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories)))
            .ToArray();
        var mode = fast ? MetadataRefreshMode.ValidationOnly : MetadataRefreshMode.Default;
        var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
        {
            MetadataRefreshMode = mode,
            ImageRefreshMode = mode,
            RefreshPaths = refreshPaths
        };

        // Non-recursive on the library folder: adds new titles and removes deleted ones without touching the rest.
        await libraryFolder.ValidateChildren(new Progress<double>(), options, recursive: false, allowRemoveRoot: false, cancellationToken: ct).ConfigureAwait(false);
        foreach (var dir in changedDirs)
        {
            // Shows are folders (seasons, episodes); movies are single files and need nothing more.
            if (_libraryManager.FindByPath(dir, true) is Folder folder)
            {
                await folder.ValidateChildren(new Progress<double>(), options, recursive: true, allowRemoveRoot: false, cancellationToken: ct).ConfigureAwait(false);
            }
        }

        if (fast && queueMetadata)
        {
            QueueMetadata(changedDirs);
        }

        return true;
    }

    /// <summary>Queues a normal metadata and image refresh (posters, overviews) for titles that were added quickly.</summary>
    public void QueueMetadataFor(IReadOnlyCollection<string> titleDirs) => QueueMetadata(titleDirs);

    /// <summary>Queues a normal metadata and image refresh (posters, overviews) for titles that were added quickly.</summary>
    private void QueueMetadata(IReadOnlyCollection<string> titleDirs)
    {
        var providers = _services.GetService<IProviderManager>();
        if (providers is null)
        {
            return;
        }

        foreach (var dir in titleDirs.Where(Directory.Exists))
        {
            var item = _libraryManager.FindByPath(dir, true)
                ?? (Directory.EnumerateFiles(dir, "*.strm").FirstOrDefault() is string file ? _libraryManager.FindByPath(file, false) : null);
            if (item is not null)
            {
                providers.QueueRefresh(
                    item.Id,
                    new MetadataRefreshOptions(new DirectoryService(_fileSystem)) { MetadataRefreshMode = MetadataRefreshMode.Default, ImageRefreshMode = MetadataRefreshMode.Default },
                    RefreshPriority.High);
            }
        }
    }

    /// <summary>
    /// Gets a changed folder's titles into Jellyfin: a targeted scan if the folder is in a library, otherwise nothing
    /// (it's logged, and the titles appear once you add the library).
    /// </summary>
    public async Task ScanIfInLibraryAsync(string root, IReadOnlyCollection<string> changedDirs, int removed, CancellationToken ct, bool fast = false, bool queueMetadata = true)
    {
        if (changedDirs.Count == 0 && removed == 0)
        {
            return;
        }

        var info = Describe(root);
        if (info.Library is null)
        {
            _logger.LogWarning("Folder {Folder} isn't in a library yet. Add a library with it under Dashboard > Libraries to see these titles", root);
            return;
        }

        await _scanLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await ScanAsync(root, changedDirs, ct, fast, queueMetadata).ConfigureAwait(false))
            {
                await FullScanAsync(ct).ConfigureAwait(false); // library added but never scanned
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Targeted scan of {Folder} failed ({Message}), queueing a full library scan", root, ex.Message);
            _libraryManager.QueueLibraryScan();
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private static bool IsInsideCatalog(string path)
    {
        var root = Path.GetFullPath(Root).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.Ordinal);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'), StringComparison.Ordinal);

    private void MoveIfUnused(string oldName, string newName)
    {
        var from = Path.Combine(Root, oldName);
        var to = CatalogBuilder.FolderFor(newName);
        if (Directory.Exists(from) && !Directory.Exists(to) && Describe(from).Library is null)
        {
            Directory.Move(from, to);
            _logger.LogInformation("Moved old search folder {From} to {To}", from, to);
        }
    }
}
