using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Alostora.RestHouse;

/// <summary>
/// Runs one shared FFmpeg process per enabled channel and exposes local HLS files.
/// The original source URL is never returned by this service.
/// </summary>
public sealed class LiveRelayService : IDisposable
{
    private sealed class Relay
    {
        public required string Id { get; init; }
        public required string Directory { get; init; }
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Process? Process;
        public DateTime LastRequestUtc = DateTime.UtcNow;
        public string? Error;
        // Input media packet counters parsed from FFmpeg demuxer diagnostics.
        public long SourceBytes;
        public long LastSourceRateBytes;
        public DateTime LastSourceRateUtc = DateTime.UtcNow;
        public double SourceMbps;
    }

    private readonly LiveStreamSettingsService _settings;
    private readonly string? _configuredFfmpeg;
    private readonly string _root;
    private readonly ConcurrentDictionary<string, Relay> _relays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _reaper;
    private volatile bool _disposed;

    public LiveRelayService(LiveStreamSettingsService settings, string? configuredFfmpeg, string root)
    {
        _settings = settings;
        _configuredFfmpeg = configuredFfmpeg;
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
        _reaper = new Timer(_ => ReapIdle(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public async Task<string?> GetPlaylistAsync(string id, CancellationToken cancellationToken)
    {
        var channel = _settings.List(enabledOnly: true).FirstOrDefault(x => x.Id == id);
        if (channel is null) return null;

        var relay = _relays.GetOrAdd(id, key => new Relay
        {
            Id = key,
            Directory = Path.Combine(_root,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..24])
        });

        await relay.Gate.WaitAsync(cancellationToken);
        try
        {
            relay.LastRequestUtc = DateTime.UtcNow;
            if (relay.Process is null || HasExited(relay.Process))
            {
                StopProcess(relay);
                Directory.CreateDirectory(relay.Directory);
                foreach (var file in Directory.EnumerateFiles(relay.Directory))
                    try { File.Delete(file); } catch { }

                var ffmpeg = ResolveFfmpeg();
                if (ffmpeg is null)
                {
                    relay.Error = "FFmpeg غير موجود. ضع ffmpeg.exe بجوار البرنامج أو حدّد مساره في إعدادات الاستراحة.";
                    return null;
                }

                var codecs = await ProbeCodecsAsync(channel.Url, cancellationToken);
                var canCopy = codecs.Video == "h264" && codecs.Audio == "aac";
                var start = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WorkingDirectory = relay.Directory
                };

                var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "warning", "-y" };
                if (channel.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    channel.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    args.AddRange(new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5" });
                args.AddRange(new[] { "-i", channel.Url, "-map", "0:v:0?", "-map", "0:a:0?" });

                if (canCopy)
                    args.AddRange(new[] { "-c:v", "copy", "-c:a", "copy" });
                else
                    args.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
                        "-c:a", "aac", "-b:a", "128k" });

                args.AddRange(new[] { "-f", "hls", "-hls_time", "4", "-hls_list_size", "8",
                    "-hls_flags", "delete_segments+append_list+independent_segments",
                    "-hls_segment_filename", "segment_%06d.ts", Path.Combine(relay.Directory, "index.m3u8") });
                // A second, local NUT remux counts the incoming media packets without
                // opening the source URL again. Its stdout is drained and discarded. This
                // remains an input-media measurement even when the HLS output is transcoded.
                args.AddRange(new[] { "-map", "0:v:0?", "-map", "0:a:0?", "-c", "copy",
                    "-flush_packets", "1", "-f", "nut", "pipe:1" });
                foreach (var arg in args) start.ArgumentList.Add(arg);

                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    if (e.Data.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                        e.Data.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                        e.Data.Contains("invalid", StringComparison.OrdinalIgnoreCase))
                    {
                        lock (relay) relay.Error = e.Data.Length > 1200 ? e.Data[^1200..] : e.Data;
                    }
                };
                try
                {
                    if (!process.Start())
                    {
                        relay.Error = "لم يتمكن ويندوز من بدء عملية FFmpeg.";
                        process.Dispose();
                        return null;
                    }
                    process.BeginErrorReadLine();
                    relay.Process = process;
                    relay.Error = null;
                    Interlocked.Exchange(ref relay.SourceBytes, 0);
                    lock (relay)
                    {
                        relay.LastSourceRateBytes = 0;
                        relay.LastSourceRateUtc = DateTime.UtcNow;
                        relay.SourceMbps = 0;
                    }
                    _ = Task.Run(async () =>
                    {
                        var buffer = new byte[64 * 1024];
                        try
                        {
                            var output = process.StandardOutput.BaseStream;
                            int read;
                            while ((read = await output.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                                Interlocked.Add(ref relay.SourceBytes, read);
                        }
                        catch { /* The relay may be stopping while the pipe is drained. */ }
                    });
                }
                catch (Exception ex)
                {
                    process.Dispose();
                    relay.Error = "فشل تشغيل FFmpeg: " + ex.Message;
                    return null;
                }
            }
        }
        finally { relay.Gate.Release(); }

        var playlist = Path.Combine(relay.Directory, "index.m3u8");
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            if (File.Exists(playlist) && new FileInfo(playlist).Length > 0)
            {
                Touch(id);
                return playlist;
            }
            if (relay.Process is { } running && HasExited(running))
            {
                relay.Error ??= "توقفت FFmpeg قبل إنشاء قائمة HLS.";
                return null;
            }
            await Task.Delay(250, cancellationToken);
        }

        relay.Error ??= "انتهت مهلة إنشاء قائمة البث. تحقق من رابط المصدر وإمكانية وصول الجهاز إليه.";
        return null;
    }

    public string? ResolveOutputFile(string id, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 80 ||
            fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal))
            return null;

        if (!fileName.Equals("index.m3u8", StringComparison.OrdinalIgnoreCase) &&
            !System.Text.RegularExpressions.Regex.IsMatch(fileName, @"^segment_\d{6}\.ts$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return null;

        if (!_relays.TryGetValue(id, out var relay)) return null;
        Touch(id);
        var root = Path.GetFullPath(relay.Directory) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(relay.Directory, fileName));
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }

    public void Touch(string id)
    {
        if (_relays.TryGetValue(id, out var relay))
            relay.LastRequestUtc = DateTime.UtcNow;
    }

    public object GetRuntimeSnapshot(string id)
    {
        if (!_relays.TryGetValue(id, out var relay))
            return new { isRunning = false, processId = (int?)null, bufferedHlsBytes = 0L,
                sourceMbps = 0d, sourceRateAvailable = false, error = (string?)null };

        var process = relay.Process;
        var running = process is not null && !HasExited(process);
        int? processId = null;
        if (running)
        {
            try { processId = process!.Id; } catch { }
        }

        var sourceBytes = Interlocked.Read(ref relay.SourceBytes);
        lock (relay)
        {
            var now = DateTime.UtcNow;
            var elapsed = (now - relay.LastSourceRateUtc).TotalSeconds;
            if (elapsed >= 0.5)
            {
                var delta = Math.Max(0, sourceBytes - relay.LastSourceRateBytes);
                relay.SourceMbps = delta * 8d / elapsed / 1_000_000d;
                relay.LastSourceRateBytes = sourceBytes;
                relay.LastSourceRateUtc = now;
            }
        }

        long bufferedBytes = 0;
        try
        {
            if (Directory.Exists(relay.Directory))
                foreach (var file in Directory.EnumerateFiles(relay.Directory, "segment_*.ts"))
                    try { bufferedBytes += new FileInfo(file).Length; } catch { }
        }
        catch { }

        return new
        {
            isRunning = running,
            processId,
            bufferedHlsBytes = bufferedBytes,
            sourceBytes,
            sourceMbps = running ? relay.SourceMbps : 0d,
            sourceRateAvailable = running && sourceBytes > 0,
            error = relay.Error
        };
    }

    public string? GetLastError(string id) =>
        _relays.TryGetValue(id, out var relay) ? relay.Error : null;

    public async Task<(bool Success, string Message)> TestSourceAsync(string url, CancellationToken cancellationToken)
    {
        if (!LiveStreamSettingsService.TryValidateUrl(url, out var validation))
            return (false, validation);

        var ffprobe = ResolveFfprobe();
        if (ffprobe is null)
            return (false, "ffprobe.exe غير موجود. يلزم توفير FFmpeg وFFprobe معاً بجوار البرنامج أو في PATH.");

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = ffprobe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "-v", "error", "-show_entries", "stream=codec_type,codec_name",
                "-of", "json", "-i", url })
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start);
            if (process is null) return (false, "تعذر بدء ffprobe.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                if (cancellationToken.IsCancellationRequested) throw;
                return (false, "انتهت مهلة اختبار المصدر بعد 15 ثانية.");
            }

            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
                return (false, "لم يتمكن FFmpeg من قراءة المصدر: " +
                    (string.IsNullOrWhiteSpace(error) ? "صيغة المصدر غير معروفة." : error.Trim()));

            using var doc = JsonDocument.Parse(output);
            var streams = doc.RootElement.TryGetProperty("streams", out var array)
                ? array.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
            var video = streams.FirstOrDefault(x => x.TryGetProperty("codec_type", out var t) && t.GetString() == "video");
            var audio = streams.FirstOrDefault(x => x.TryGetProperty("codec_type", out var t) && t.GetString() == "audio");
            if (streams.Length == 0) return (false, "تم الوصول للمصدر لكن لم يتم العثور على مسار صوت أو فيديو.");

            static string Codec(JsonElement item) =>
                item.ValueKind == JsonValueKind.Undefined ? "غير موجود" :
                item.TryGetProperty("codec_name", out var value) ? value.GetString() ?? "غير معروف" : "غير معروف";

            return (true, $"المصدر قابل للقراءة. الفيديو: {Codec(video)}، الصوت: {Codec(audio)}.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, "تعذر اختبار المصدر: " + ex.GetBaseException().Message); }
    }

    private async Task<(string? Video, string? Audio, long Bitrate)> ProbeCodecsAsync(string url, CancellationToken cancellationToken)
    {
        var ffprobe = ResolveFfprobe();
        if (ffprobe is null) return (null, null, 0);
        try
        {
            var start = new ProcessStartInfo { FileName = ffprobe, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-show_entries", "stream=codec_type,codec_name,bit_rate:format=bit_rate", "-of", "json", url })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return (null, null, 0);
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                return (null, null, 0);
            }
            var output = await outputTask;
            _ = await errorTask;
            if (process.ExitCode != 0) return (null, null, 0);
            using var doc = JsonDocument.Parse(output);
            string? video = null, audio = null;
            long streamBitrate = 0;
            if (doc.RootElement.TryGetProperty("streams", out var streams))
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = stream.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                    var codec = stream.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
                    if (type == "video" && video is null) video = codec;
                    if (type == "audio" && audio is null) audio = codec;
                    if (stream.TryGetProperty("bit_rate", out var streamRate) &&
                        long.TryParse(streamRate.ToString(), out var parsedRate) && parsedRate > 0)
                        streamBitrate += parsedRate;
                }
            if (streamBitrate == 0 && doc.RootElement.TryGetProperty("format", out var format) &&
                format.TryGetProperty("bit_rate", out var formatRate))
                long.TryParse(formatRate.ToString(), out streamBitrate);
            return (video, audio, Math.Max(0, streamBitrate));
        }
        catch { return (null, null, 0); }
    }

    private string? ResolveFfmpeg()
    {
        if (!string.IsNullOrWhiteSpace(_configuredFfmpeg) && File.Exists(_configuredFfmpeg))
            return _configuredFfmpeg;
        var beside = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        if (File.Exists(beside)) return beside;
        return FindOnPath(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
    }

    private string? ResolveFfprobe()
    {
        var ffmpeg = ResolveFfmpeg();
        if (ffmpeg is null) return null;
        var beside = Path.Combine(Path.GetDirectoryName(ffmpeg)!,
            OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        return File.Exists(beside) ? beside : FindOnPath(OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
    }

    private static string? FindOnPath(string name)
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(folder.Trim('"'), name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private void ReapIdle()
    {
        if (_disposed) return;
        foreach (var relay in _relays.Values)
        {
            if (DateTime.UtcNow - relay.LastRequestUtc < TimeSpan.FromSeconds(12)) continue;
            if (!relay.Gate.Wait(0)) continue;
            try
            {
                if (DateTime.UtcNow - relay.LastRequestUtc >= TimeSpan.FromSeconds(12))
                {
                    StopProcess(relay);
                    try
                    {
                        if (Directory.Exists(relay.Directory))
                            foreach (var file in Directory.EnumerateFiles(relay.Directory))
                                try { File.Delete(file); } catch { }
                    }
                    catch { }
                }
            }
            finally { relay.Gate.Release(); }
        }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; } catch { return true; }
    }

    private static void StopProcess(Relay relay)
    {
        var process = relay.Process;
        relay.Process = null;
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(true); } catch { }
        try { process.Dispose(); } catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        _reaper.Dispose();
        foreach (var relay in _relays.Values) StopProcess(relay);
        _relays.Clear();
    }
}
