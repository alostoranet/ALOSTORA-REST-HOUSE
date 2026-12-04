using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Alostora.RestHouse;

/// <summary>
/// One shared FFmpeg process per enabled channel. HLS output is served locally
/// by the dedicated live-TV listener; source URLs are never returned to viewers.
/// </summary>
public sealed class LiveRelayService : IDisposable
{
    private sealed class Relay
    {
        public required string Id { get; init; }
        public required string Directory { get; init; }
        public Process? Process;
        public DateTime LastRequestUtc;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public string? Error;
    }

    private readonly LiveStreamSettingsService _settings;
    private readonly string? _configuredFfmpeg;
    private readonly string _root;
    private readonly ConcurrentDictionary<string, Relay> _relays = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _reaper;
    private bool _disposed;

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
            Directory = Path.Combine(_root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..24]),
            LastRequestUtc = DateTime.UtcNow
        });

        await relay.Gate.WaitAsync(cancellationToken);
        try
        {
            relay.LastRequestUtc = DateTime.UtcNow;
            if (relay.Process is null || relay.Process.HasExited)
            {
                StopProcess(relay);
                Directory.CreateDirectory(relay.Directory);
                foreach (var file in Directory.EnumerateFiles(relay.Directory))
                    try { File.Delete(file); } catch { }
                var ffmpeg = ResolveFfmpeg();
                if (ffmpeg is null)
                {
                    relay.Error = "لم يتم العثور على FFmpeg. حدّد مسار ffmpeg.exe من إعدادات التطبيق أو أضفه إلى PATH.";
                    return null;
                }

                var codecs = await ProbeCodecsAsync(channel.Url, cancellationToken);
                var copy = codecs.Video == "h264" && codecs.Audio == "aac";
                var start = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = relay.Directory
                };
                var argumentsList = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "warning", "-y",
                    "-i", channel.Url, "-map", "0:v:0?", "-map", "0:a:0?" };
                if (copy)
                    argumentsList.AddRange(new[] { "-c:v", "copy", "-c:a", "copy" });
                else
                    argumentsList.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
                        "-c:a", "aac", "-b:a", "128k" });
                argumentsList.AddRange(new[] { "-f", "hls", "-hls_time", "4", "-hls_list_size", "8",
                    "-hls_flags", "delete_segments+append_list+independent_segments",
                    "-hls_segment_filename", "segment_%06d.ts", Path.Combine(relay.Directory, "index.m3u8") });
                foreach (var arg in argumentsList) start.ArgumentList.Add(arg);

                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data)) relay.Error = e.Data;
                };
                try
                {
                    if (!process.Start()) { relay.Error = "تعذر تشغيل FFmpeg."; process.Dispose(); return null; }
                    process.BeginErrorReadLine();
                    relay.Process = process;
                    relay.Error = null;
                }
                catch (Exception ex)
                {
                    process.Dispose();
                    relay.Error = "تعذر تشغيل FFmpeg: " + ex.Message;
                    return null;
                }
            }
        }
        finally { relay.Gate.Release(); }

        var playlist = Path.Combine(relay.Directory, "index.m3u8");
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until && !cancellationToken.IsCancellationRequested)
        {
            if (File.Exists(playlist) && new FileInfo(playlist).Length > 0) return playlist;
            if (relay.Process is { HasExited: true })
            {
                relay.Error ??= "توقفت عملية FFmpeg قبل إنشاء قائمة البث.";
                return null;
            }
            await Task.Delay(250, cancellationToken);
        }
        relay.Error ??= "انتهت مهلة تجهيز البث. تحقق من رابط المصدر وإمكانية الوصول إليه.";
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
        var relay = _relays.GetValueOrDefault(id);
        if (relay is null) return null;
        var root = Path.GetFullPath(relay.Directory) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(relay.Directory, fileName));
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }

    public string? GetLastError(string id) => _relays.TryGetValue(id, out var relay) ? relay.Error : null;

    public async Task<(bool Success, string Message)> TestSourceAsync(string url, CancellationToken cancellationToken)
    {
        var ffprobe = ResolveFfprobe();
        if (ffprobe is null)
            return (false, "تعذر الاختبار: لم يتم العثور على ffprobe.exe بجوار FFmpeg أو في PATH.");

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
            foreach (var arg in new[] { "-v", "error", "-show_entries", "stream=codec_type,codec_name", "-of", "json", url })
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start);
            if (process is null) return (false, "تعذر تشغيل ffprobe.");
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                if (cancellationToken.IsCancellationRequested) throw;
                return (false, "انتهت مهلة اختبار المصدر بعد 15 ثانية. تحقق من الرابط وإمكانية الوصول إليه.");
            }

            var output = await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0)
                return (false, "تعذر قراءة المصدر بواسطة FFmpeg: " + (string.IsNullOrWhiteSpace(error) ? "لم يتم التعرف على صيغة البث." : error.Trim()));

            using var document = JsonDocument.Parse(output);
            var streams = document.RootElement.TryGetProperty("streams", out var items)
                ? items.EnumerateArray().ToArray()
                : Array.Empty<JsonElement>();
            var video = streams.FirstOrDefault(x => x.TryGetProperty("codec_type", out var type) && type.GetString() == "video");
            var audio = streams.FirstOrDefault(x => x.TryGetProperty("codec_type", out var type) && type.GetString() == "audio");
            if (streams.Length == 0) return (false, "تم الوصول للمصدر لكن لم يتم العثور على مسارات صوت أو فيديو.");
            var videoName = video.ValueKind == JsonValueKind.Undefined ? "غير موجود" :
                video.TryGetProperty("codec_name", out var vc) ? vc.GetString() ?? "غير معروف" : "غير معروف";
            var audioName = audio.ValueKind == JsonValueKind.Undefined ? "غير موجود" :
                audio.TryGetProperty("codec_name", out var ac) ? ac.GetString() ?? "غير معروف" : "غير معروف";
            return (true, $"المصدر قابل للقراءة بواسطة FFmpeg. الفيديو: {videoName}، الصوت: {audioName}.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (false, "تعذر اختبار المصدر: " + ex.Message); }
    }

    private async Task<(string? Video, string? Audio)> ProbeCodecsAsync(string url, CancellationToken cancellationToken)
    {
        var ffprobe = ResolveFfprobe();
        if (ffprobe is null) return (null, null);
        try
        {
            var start = new ProcessStartInfo { FileName = ffprobe, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-show_entries", "stream=codec_type,codec_name", "-of", "json", url })
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start);
            if (process is null) return (null, null);
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            await process.WaitForExitAsync(timeout.Token);
            _ = await error;
            if (process.ExitCode != 0) return (null, null);
            using var doc = JsonDocument.Parse(await output);
            string? video = null, audio = null;
            if (doc.RootElement.TryGetProperty("streams", out var streams))
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = stream.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                    var codec = stream.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
                    if (type == "video" && video is null) video = codec;
                    if (type == "audio" && audio is null) audio = codec;
                }
            return (video, audio);
        }
        catch { return (null, null); }
    }

    private string? ResolveFfmpeg()
    {
        if (!string.IsNullOrWhiteSpace(_configuredFfmpeg) && File.Exists(_configuredFfmpeg)) return _configuredFfmpeg;
        var beside = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(beside)) return beside;
        return FindOnPath("ffmpeg.exe") ?? FindOnPath("ffmpeg");
    }

    private string? ResolveFfprobe()
    {
        var ffmpeg = ResolveFfmpeg();
        if (ffmpeg is null) return null;
        var beside = Path.Combine(Path.GetDirectoryName(ffmpeg)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        return File.Exists(beside) ? beside : FindOnPath(OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
    }

    private static string? FindOnPath(string name)
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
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
            if (DateTime.UtcNow - relay.LastRequestUtc < TimeSpan.FromSeconds(10)) continue;
            if (!relay.Gate.Wait(0)) continue;
            try
            {
                if (DateTime.UtcNow - relay.LastRequestUtc >= TimeSpan.FromSeconds(10))
                {
                    StopProcess(relay);
                    // Keep the relay entry: a request may already hold this instance while
                    // the reaper owns its gate. Reusing it avoids orphaned FFmpeg processes.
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
