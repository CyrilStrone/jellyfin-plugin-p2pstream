using System.Collections.Concurrent;

namespace Jellyfin.Plugin.P2PStream.Providers;

/// <summary>
/// Marks the titles Jellyfin is answering a Play request (PlaybackInfo) for. For a .strm item Jellyfin always re-checks
/// the stream at that point (a full metadata refresh with ffprobe), analysing up to 200 s of video with its default
/// settings. ffprobe only needs the container header (a few KB for MKV) to list the tracks and running time; waiting for
/// the whole 40 MB it used to get took minutes on a slow first start, so TV apps timed out with "unable to load this
/// item". While a title is marked, the play endpoint gives a from-the-start read only the first <see cref="CheckBytes"/>
/// and at most <see cref="CheckTimeLimit"/>: ffprobe treats the end as end of file and answers with the tracks it found.
/// Playback itself only starts after the answer and is not limited.
/// </summary>
public static class PlaybackInfoWindow
{
    /// <summary>How much of the start of a release Jellyfin's check gets.</summary>
    public const long CheckBytes = 2L << 20;

    /// <summary>How long Jellyfin's check may spend reading the release before it's ended early.</summary>
    public static readonly TimeSpan CheckTimeLimit = TimeSpan.FromSeconds(8);

    private static readonly ConcurrentDictionary<string, int> Active = new();

    // Windows whose one capped read was used: only Jellyfin's own check (the first read from the start) is cut short,
    // not another player that happens to start at the same moment.
    private static readonly ConcurrentDictionary<string, byte> Used = new();

    public static IDisposable Begin(string key)
    {
        Active.AddOrUpdate(key, 1, (_, n) => n + 1);
        Used.TryRemove(key, out _);
        return new Mark(key);
    }

    public static bool IsActive(string key) => Active.TryGetValue(key, out var n) && n > 0;

    /// <summary>True once per window: the read that gets capped.</summary>
    public static bool TakeCheck(string key) => IsActive(key) && Used.TryAdd(key, 0);

    private sealed class Mark(string key) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                if (Active.AddOrUpdate(key, 0, (_, n) => Math.Max(0, n - 1)) == 0)
                {
                    Used.TryRemove(key, out _);
                }
            }
        }
    }
}
