using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Alostora.RestHouse;

/// <summary>
/// Pulls each enabled source once with FFmpeg and publishes one shared HLS output
/// for every LAN viewer. Clients never connect to the original source URL.
/// </summary>
public sealed class LiveRelayService : BackgroundService
{
    private sealed class RelayState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Process? Process;
        public DateTime LastAccessUtc = DateTime.UtcNow;
        public readonly ConcurrentQueue<string> RecentErrors = new();
        public string DirectoryPath = "";
    }

    private static readonly Regex SafeId = new("^[a-fA-F0-9]{16,64}$", RegexOptions.Compiled);
    private static readonly Regex SafeSegment = new("^segment_[0-9]{6,12}\\.ts$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly string _root;
    private readonly LiveChannelService _channels;
    private readonly MediaConversionService _media;
    private readonly ConcurrentDictionary<string, RelayState> _states = new(StringComparer.OrdinalIgnoreCase);

    public LiveRelayService(string root, LiveChannelService channels, MediaConversionService media)
    {
        _root = Path.Combine(root, "LiveRelay");
        _channels = channels;
        _media = media;
        Directory.CreateDirectory(_root);
    }

    public async Task<string> GetPlaylistPathAsync(string channelId, CancellationToken cancellationToken)
    {
        if (!SafeId.IsMatch(channelId))
            throw new ArgumentException("معرّف القناة غير صالح.");
        var channel = _channels.List(enabledOnly: true).FirstOrDefault(x => x.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase));
        if (channel is null)
            throw new FileNotFoundException("القناة غير موجودة أو غير مفعلة.");

        var state = _states.GetOrAdd(channelId, id => new RelayState
        {
            DirectoryPath = Path.Combine(_root, id)
        });

        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            state.LastAccessUtc = DateTime.UtcNow;
            if (state.Process is null || state.Process.HasExited)
            {
                var existingPlaylist = Path.Combine(state.DirectoryPath, "index.m3u8");
                var completedVod = false;
                try { completedVod = File.Exists(existingPlaylist) && File.ReadAllText(existingPlaylist).Contains("#EXT-X-ENDLIST", StringComparison.Ordinal); } catch { }
                if (!completedVod)
                {
                await StopProcessLockedAsync(state);
                var tools = _media.GetToolStatus();
                if (!tools.Available || string.IsNullOrWhiteSpace(tools.FfmpegPath) || !File.Exists(tools.FfmpegPath))
                    throw new InvalidOperationException("يلزم إعداد FFmpeg وFFprobe من إعدادات البرنامج أولاً حتى يعيد السيرفر بث القنوات محلياً.");

                Directory.CreateDirectory(state.DirectoryPath);
                foreach (var file in Directory.EnumerateFiles(state.DirectoryPath))
                {
                    try { File.Delete(file); } catch { }
                }

                var playlist = Path.Combine(state.DirectoryPath, "index.m3u8");
                var segmentPattern = "segment_%06d.ts";
                var start = new ProcessStartInfo
                {
                    FileName = tools.FfmpegPath,
                    WorkingDirectory = state.DirectoryPath,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                foreach (var arg in new[]
                {
                    "-nostdin", "-hide_banner", "-loglevel", "warning", "-y",
                    "-thread_queue_size", "1024", "-i", channel.Url,
                    "-map", "0:v:0?", "-map", "0:a:0?",
                    "-vf", "scale=w='min(1280,iw)':h=-2",
                    "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
                    "-pix_fmt", "yuv420p", "-profile:v", "main", "-crf", "23",
                    "-g", "100", "-keyint_min", "100", "-sc_threshold", "0",
                    "-c:a", "aac", "-b:a", "128k", "-ac", "2",
                    "-max_muxing_queue_size", "1024",
                    "-f", "hls", "-hls_time", "4", "-hls_list_size", "8",
                    "-hls_delete_threshold", "2",
                    "-hls_flags", "delete_segments+append_list+independent_segments",
                    "-hls_segment_filename", segmentPattern, playlist
                })
                    start.ArgumentList.Add(arg);

                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                process.ErrorDataReceived += (sender, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    state.RecentErrors.Enqueue(e.Data);
                    while (state.RecentErrors.Count > 20) state.RecentErrors.TryDequeue(out var dropped);
                };
                if (!process.Start())
                    throw new InvalidOperationException("تعذر تشغيل FFmpeg لإعادة بث القناة.");
                process.BeginErrorReadLine();
                _ = process.StandardOutput.ReadToEndAsync();
                state.Process = process;
                }
            }
        }
        finally
        {
            state.Gate.Release();
        }

        var outputPlaylist = Path.Combine(state.DirectoryPath, "index.m3u8");
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(outputPlaylist) && new FileInfo(outputPlaylist).Length > 0)
                return outputPlaylist;

            if (state.Process is null || state.Process.HasExited)
            {
                var detail = string.Join(" | ", state.RecentErrors.ToArray().TakeLast(5));
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                    ? "انتهى مصدر البث قبل إنشاء القناة المحلية. تحقق من الرابط أو صيغة البث."
                    : "تعذر تشغيل مصدر البث: " + detail);
            }
            await Task.Delay(250, cancellationToken);
        }

        var lastErrors = string.Join(" | ", state.RecentErrors.ToArray().TakeLast(5));
        throw new TimeoutException(string.IsNullOrWhiteSpace(lastErrors)
            ? "تأخر مصدر البث في تجهيز البث المحلي."
            : "تأخر تجهيز البث المحلي: " + lastErrors);
    }

    public async Task StopChannelAsync(string channelId)
    {
        if (!SafeId.IsMatch(channelId) || !_states.TryGetValue(channelId, out var state))
            return;
        await state.Gate.WaitAsync();
        try
        {
            await StopProcessLockedAsync(state);
            try
            {
                if (Directory.Exists(state.DirectoryPath))
                    foreach (var file in Directory.EnumerateFiles(state.DirectoryPath))
                        try { File.Delete(file); } catch { }
            }
            catch { }
        }
        finally { state.Gate.Release(); }
    }

    public string? ResolveSegmentPath(string channelId, string fileName)
    {
        if (!SafeId.IsMatch(channelId) || !SafeSegment.IsMatch(fileName) || Path.GetFileName(fileName) != fileName)
            return null;
        if (!_channels.List(enabledOnly: true).Any(x => x.Id.Equals(channelId, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (!_states.TryGetValue(channelId, out var state))
            return null;
        var path = Path.Combine(state.DirectoryPath, fileName);
        if (!File.Exists(path))
            return null;
        state.LastAccessUtc = DateTime.UtcNow;
        return path;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                foreach (var state in _states.Values)
                {
                    if (DateTime.UtcNow - state.LastAccessUtc < TimeSpan.FromSeconds(75))
                        continue;
                    if (!await state.Gate.WaitAsync(0, stoppingToken))
                        continue;
                    try
                    {
                        if (DateTime.UtcNow - state.LastAccessUtc >= TimeSpan.FromSeconds(75))
                        {
                            await StopProcessLockedAsync(state);
                            try
                            {
                                if (Directory.Exists(state.DirectoryPath))
                                    foreach (var file in Directory.EnumerateFiles(state.DirectoryPath))
                                        try { File.Delete(file); } catch { }
                            }
                            catch { }
                        }
                    }
                    finally { state.Gate.Release(); }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var state in _states.Values)
        {
            await state.Gate.WaitAsync(cancellationToken);
            try { await StopProcessLockedAsync(state); }
            finally { state.Gate.Release(); }
        }
        await base.StopAsync(cancellationToken);
    }

    private static async Task StopProcessLockedAsync(RelayState state)
    {
        var process = state.Process;
        state.Process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch { }
        finally { process.Dispose(); }
    }
}
