using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.P2PStream.Providers;

namespace Jellyfin.Plugin.P2PStream.Virtual;

/// <summary>The kinds of items that exist only in search results and on title pages until Play is pressed.</summary>
public enum VirtualKind : byte
{
    Movie = 1,
    Series = 2,
    Season = 3,
    Episode = 4
}

/// <summary>
/// A virtual item's identity. Jellyfin clients only pass item ids around, so the TMDB id and the season/episode are
/// packed into a deterministic GUID. Such a GUID never matches a real library item.
/// </summary>
public readonly record struct VirtualRef(VirtualKind Kind, int TmdbId, int Season = 0, int Episode = 0)
{
    private const byte Magic0 = (byte)'P';
    private const byte Magic1 = (byte)'2';
    private const byte Magic2 = (byte)'P';
    private const byte Magic3 = (byte)'V';

    public bool IsMovie => Kind == VirtualKind.Movie;

    public Guid ToGuid()
    {
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        b[0] = Magic0;
        b[1] = Magic1;
        b[2] = Magic2;
        b[3] = Magic3;
        b[4] = (byte)Kind;
        BinaryPrimitives.WriteInt32BigEndian(b.Slice(5, 4), TmdbId);
        BinaryPrimitives.WriteUInt16BigEndian(b.Slice(9, 2), (ushort)Math.Clamp(Season, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(b.Slice(11, 2), (ushort)Math.Clamp(Episode, 0, ushort.MaxValue));
        return new Guid(b);
    }

    public MediaRequest? ToMediaRequest() => Kind switch
    {
        VirtualKind.Movie => new MediaRequest { Kind = MediaKind.Movie, TmdbId = TmdbId },
        VirtualKind.Episode => new MediaRequest { Kind = MediaKind.Episode, TmdbId = TmdbId, Season = Season, Episode = Episode },
        _ => null
    };

    public static bool TryDecode(Guid id, out VirtualRef value)
    {
        value = default;
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b);
        if (b[0] != Magic0 || b[1] != Magic1 || b[2] != Magic2 || b[3] != Magic3)
        {
            return false;
        }

        var kind = (VirtualKind)b[4];
        if (kind is not (VirtualKind.Movie or VirtualKind.Series or VirtualKind.Season or VirtualKind.Episode))
        {
            return false;
        }

        var tmdb = BinaryPrimitives.ReadInt32BigEndian(b.Slice(5, 4));
        if (tmdb <= 0)
        {
            return false;
        }

        value = new VirtualRef(
            kind,
            tmdb,
            BinaryPrimitives.ReadUInt16BigEndian(b.Slice(9, 2)),
            BinaryPrimitives.ReadUInt16BigEndian(b.Slice(11, 2)));
        return true;
    }
}

/// <summary>
/// Maps a version's id (shown in Jellyfin's Version menu and sent back on Play) to the virtual title it belongs to and
/// the P2P Stream release id. Saved to disk so a chosen version still resolves after a restart.
/// </summary>
public static class VirtualVersionRegistry
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(60);
    private static readonly object Gate = new();
    private static Dictionary<Guid, Owner>? _map;

    private sealed record Owner(Guid Item, string ReleaseId, DateTime Seen);

    private static string FilePath => Path.Combine(Plugin.Instance!.DataFolderPath, "virtual-versions.json");

    private static Dictionary<Guid, Owner> Map
    {
        get
        {
            if (_map is not null)
            {
                return _map;
            }

            lock (Gate)
            {
                if (_map is null)
                {
                    var map = new Dictionary<Guid, Owner>();
                    try
                    {
                        if (File.Exists(FilePath)
                            && JsonSerializer.Deserialize<Dictionary<Guid, Owner>>(File.ReadAllText(FilePath)) is { } data)
                        {
                            foreach (var (id, owner) in data.Where(kv => DateTime.UtcNow - kv.Value.Seen < Keep))
                            {
                                map[id] = owner;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // Only means versions have to be listed again.
                    }

                    _map = map;
                }

                return _map;
            }
        }
    }

    public static Guid Register(Guid ownerItem, string releaseId)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("p2pvirtual|" + ownerItem.ToString("N") + "|" + releaseId));
        var id = new Guid(bytes);
        lock (Gate)
        {
            var map = Map;
            var isNew = !map.TryGetValue(id, out var old) || old.Item != ownerItem || old.ReleaseId != releaseId;
            map[id] = new Owner(ownerItem, releaseId, DateTime.UtcNow);
            if (isNew)
            {
                SaveLocked(map);
            }
        }

        return id;
    }

    public static bool TryGet(Guid versionId, out Guid ownerItem, out string releaseId)
    {
        lock (Gate)
        {
            if (Map.TryGetValue(versionId, out var owner))
            {
                ownerItem = owner.Item;
                releaseId = owner.ReleaseId;
                return true;
            }
        }

        ownerItem = Guid.Empty;
        releaseId = string.Empty;
        return false;
    }

    private static void SaveLocked(Dictionary<Guid, Owner> map)
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var now = DateTime.UtcNow;
            var data = map.Where(kv => now - kv.Value.Seen < Keep).ToDictionary(kv => kv.Key, kv => kv.Value);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception)
        {
            // Next registration tries again.
        }
    }
}
