using System.Collections.Concurrent;

namespace Alostora.RestHouse;

/// <summary>Tracks active live viewers and bytes served by the local HLS relay.</summary>
public sealed class LiveViewerTracker
{
    private sealed class ChannelState
    {
        public readonly ConcurrentDictionary<string, DateTime> Viewers = new(StringComparer.Ordinal);
        public long DeliveredBytes;
        public long PreviousBytes;
        public DateTime PreviousSampleUtc = DateTime.UtcNow;
        public double DeliveredMbps;
    }

    private readonly ConcurrentDictionary<string, ChannelState> _channels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ViewerTimeout = TimeSpan.FromSeconds(20);

    private ChannelState Get(string channelId) => _channels.GetOrAdd(channelId, _ => new ChannelState());

    public void Heartbeat(string channelId, string viewerId)
    {
        if (string.IsNullOrWhiteSpace(viewerId) || viewerId.Length > 100) return;
        Get(channelId).Viewers[viewerId] = DateTime.UtcNow;
    }

    public void Leave(string channelId, string viewerId)
    {
        if (_channels.TryGetValue(channelId, out var state) && !string.IsNullOrWhiteSpace(viewerId))
            state.Viewers.TryRemove(viewerId, out _);
    }

    public void AddDeliveredBytes(string channelId, long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref Get(channelId).DeliveredBytes, bytes);
    }

    public object Snapshot(string channelId)
    {
        var state = Get(channelId);
        var now = DateTime.UtcNow;
        foreach (var viewer in state.Viewers)
            if (now - viewer.Value > ViewerTimeout)
                state.Viewers.TryRemove(viewer.Key, out _);

        var total = Interlocked.Read(ref state.DeliveredBytes);
        lock (state)
        {
            var seconds = Math.Max(0.1, (now - state.PreviousSampleUtc).TotalSeconds);
            state.DeliveredMbps = Math.Max(0, (total - state.PreviousBytes) * 8d / seconds / 1_000_000d);
            state.PreviousBytes = total;
            state.PreviousSampleUtc = now;
            return new
            {
                viewers = state.Viewers.Count,
                deliveredBytes = total,
                deliveredMbps = Math.Round(state.DeliveredMbps, 2)
            };
        }
    }
}
