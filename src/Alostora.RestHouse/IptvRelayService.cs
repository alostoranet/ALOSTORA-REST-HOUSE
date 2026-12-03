using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Alostora.RestHouse;

public sealed record IptvStartSessionRequest(string ChannelId);
public sealed record IptvStartSessionResponse(bool Started, string? LeaseId, string? ChannelId,
    string? ChannelName, string? PlaybackUrl, string Message);
public sealed record IptvRelayStatus(int ActiveChannels, int Viewers, int MaximumConcurrentChannels, int IdleStopSeconds);
public sealed record IptvRelaySettings(int MaximumConcurrentChannels, int IdleStopSeconds);
public sealed record IptvRelaySettingsRequest(int MaximumConcurrentChannels, int IdleStopSeconds);
public sealed record IptvSourceTestRequest(string SourceUrl);
public sealed record IptvSourceTestResult(bool Success, string Message, string? DetectedType);

/// <summary>
/// Pulls each published IPTV channel once and shares its local HLS output with LAN viewers.
/// No video or audio transcoding is performed; FFmpeg remuxes with stream copy.
/// </summary>
public sealed class IptvRelayService : IHostedService
{
    private sealed class RelaySession
    {
        public required string ChannelId { get; init; }
        public required string DirectoryPath { get; init; }
        public required Process Process { get; init; }
        public ConcurrentDictionary<string, DateTime> Leases { get; } = new(StringComparer.Ordinal);
        public DateTime? IdleSinceUtc { get; set; }
        public string LastError { get; set; } = "";
        public Task? ErrorReader { get; set; }
    }

    private readonly IptvChannelService _channels;
    private readonly string? _configuredFfmpeg;
    private readonly string _streamRoot;
    private readonly string _settingsPath;
    private int _maximumConcurrentChannels;
    private int _idleStopSeconds;
    private readonly TimeSpan _leaseTimeout = TimeSpan.FromSeconds(45);
    private readonly ConcurrentDictionary<string, RelaySession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RelaySession> _leases = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _settingsLock = new();
    private readonly HttpClient _sourceTestHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    private readonly CancellationTokenSource _cleanupCancellation = new();
    private Task? _cleanupTask;

    public IptvRelayService(IptvChannelService channels, string? configuredFfmpeg, string streamRoot,
        int maximumConcurrentChannels = 2, int idleStopSeconds = 10, string? settingsPath = null)
    {
        _channels = channels;
        _configuredFfmpeg = configuredFfmpeg;
        _streamRoot = Path.GetFullPath(streamRoot);
        Directory.CreateDirectory(_streamRoot);
        _settingsPath = Path.GetFullPath(settingsPath ?? Path.Combine(Path.GetDirectoryName(_streamRoot)!, "iptv-settings.json"));

        var saved = LoadSettings();
        _maximumConcurrentChannels = Math.Clamp(saved?.MaximumConcurrentChannels ?? maximumConcurrentChannels, 1, 20);
        _idleStopSeconds = Math.Clamp(saved?.IdleStopSeconds ?? idleStopSeconds, 0, 300);
    }

    public IptvRelaySettings GetSettings() =>
        new(Volatile.Read(ref _maximumConcurrentChannels), Volatile.Read(ref _idleStopSeconds));

    public IptvRelaySettings UpdateSettings(int maximumConcurrentChannels, int idleStopSeconds)
    {
        if (maximumConcurrentChannels is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrentChannels), "الحد الأقصى للقنوات يجب أن يكون بين 1 و20.");
        if (idleStopSeconds is < 0 or > 300)
            throw new ArgumentOutOfRangeException(nameof(idleStopSeconds), "مهلة الإيقاف يجب أن تكون بين 0 و300 ثانية.");

        var updated = new IptvRelaySettings(maximumConcurrentChannels, idleStopSeconds);
        lock (_settingsLock)
        {
            var temp = _settingsPath + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _settingsPath, overwrite: true);
            Volatile.Write(ref _maximumConcurrentChannels, maximumConcurrentChannels);
            Volatile.Write(ref _idleStopSeconds, idleStopSeconds);
        }
        return updated;
    }

    private IptvRelaySettings? LoadSettings()
    {
        if (!File.Exists(_settingsPath)) return null;
        try { return JsonSerializer.Deserialize<IptvRelaySettings>(File.ReadAllText(_settingsPath)); }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cleanupTask = CleanupLoopAsync(_cleanupCancellation.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cleanupCancellation.Cancel();
        if (_cleanupTask is not null)
        {
            try { await _cleanupTask; }
            catch (OperationCanceledException) { }
        }

        RelaySession[] sessions;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
            _leases.Clear();
        }
        finally { _gate.Release(); }

        foreach (var session in sessions)
            await StopSessionAsync(session);
    }

    public async Task<IptvSourceTestResult> TestSourceAsync(string sourceUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return new(false, "الرابط يجب أن يكون HTTP أو HTTPS صالحاً دون بيانات دخول مضمّنة.", null);

        for (var redirect = 0; redirect <= 3; redirect++)
        {
            if (!await IsSafePublicSourceAsync(uri.AbsoluteUri, cancellationToken))
                return new(false, "تم رفض عنوان المصدر لأنه ليس عنواناً عاماً آمناً.", null);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, 4095);
            HttpResponseMessage response;
            try { response = await _sourceTestHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return new(false, "تعذر الاتصال بمصدر القناة: " + ex.Message, null);
            }

            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
                {
                    if (redirect == 3) return new(false, "تجاوز المصدر الحد المسموح لإعادة التوجيه.", null);
                    if (!Uri.TryCreate(uri, response.Headers.Location, out var nextUri))
                        return new(false, "أعاد المصدر رابط تحويل غير صالح.", null);
                    uri = nextUri;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    return new(false, $"أعاد المصدر حالة HTTP {(int)response.StatusCode}.", null);

                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    var buffer = new byte[4096];
                    var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
                    var prefix = System.Text.Encoding.UTF8.GetString(buffer, 0, read).TrimStart('\uFEFF', '\r', '\n', ' ', '\t');
                    var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                    var path = uri.AbsolutePath;

                    if (prefix.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                        mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!prefix.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                            return new(false, "الرابط يشير إلى قائمة HLS لكن محتواها لا يبدأ بترويسة #EXTM3U.", "HLS");
                        return new(true, "نجح الاتصال وتم التعرف على قائمة HLS/M3U8.", "HLS/M3U8");
                    }

                    var isTransportStream = mediaType.Contains("mp2t", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
                        (read >= 377 && buffer[0] == 0x47 && buffer[188] == 0x47 && buffer[376] == 0x47);
                    if (isTransportStream)
                        return new(true, "نجح الاتصال وتم التعرف على مصدر MPEG-TS.", "MPEG-TS");

                    return new(false, "المصدر متاح، لكن لم يتم التعرف عليه كقائمة HLS/M3U8 أو MPEG-TS.", mediaType);
                }
                catch (Exception ex) when (ex is IOException or TaskCanceledException)
                {
                    return new(false, "تعذر قراءة بيانات المصدر: " + ex.Message, null);
                }
            }
        }

        return new(false, "تعذر التحقق من المصدر.", null);
    }

    public async Task<IptvStartSessionResponse> StartChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        var channel = _channels.Get(channelId);
        if (channel is null || !channel.IsEnabled || !channel.IsPublished)
            return new(false, null, null, null, null, "القناة غير متاحة أو لم يتم نشرها.");

        var ffmpeg = ResolveFfmpeg();
        if (ffmpeg is null)
            return new(false, null, channel.Id, channel.Name, null, "لم يتم العثور على FFmpeg. أضف ffmpeg.exe من إعدادات البرنامج أولاً.");

        if (!await IsSafePublicSourceAsync(channel.SourceUrl, cancellationToken))
            return new(false, null, channel.Id, channel.Name, null,
                "تعذر قبول مصدر القناة: يجب أن يكون عنوان HTTP/HTTPS عاماً ويمكن الوصول إليه بأمان.");

        RelaySession? session = null;
        RelaySession? staleSession = null;
        string leaseId;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_sessions.TryGetValue(channel.Id, out var existing) && IsRunning(existing.Process))
            {
                session = existing;
            }
            else
            {
                if (existing is not null)
                {
                    _sessions.TryRemove(channel.Id, out _);
                    staleSession = existing;
                }

                if (_sessions.Count >= Volatile.Read(ref _maximumConcurrentChannels))
                    return new(false, null, channel.Id, channel.Name, null,
                        $"وصل البرنامج إلى الحد الأقصى للقنوات المتزامنة ({_maximumConcurrentChannels}).");

                var outputDirectory = Path.Combine(_streamRoot, channel.Id, Guid.NewGuid().ToString("N"));
                try
                {
                    if (Directory.Exists(outputDirectory))
                        Directory.Delete(outputDirectory, recursive: true);
                    Directory.CreateDirectory(outputDirectory);

                    var startInfo = CreateStartInfo(ffmpeg, channel.SourceUrl, outputDirectory);
                    var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                    if (!process.Start())
                    {
                        process.Dispose();
                        return new(false, null, channel.Id, channel.Name, null, "تعذر بدء عملية FFmpeg.");
                    }

                    session = new RelaySession
                    {
                        ChannelId = channel.Id,
                        DirectoryPath = outputDirectory,
                        Process = process
                    };
                    session.ErrorReader = DrainErrorsAsync(session);
                    _sessions[channel.Id] = session;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    try { if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, true); } catch { }
                    return new(false, null, channel.Id, channel.Name, null, "تعذر بدء سحب القناة: " + ex.Message);
                }
            }

            leaseId = Guid.NewGuid().ToString("N");
            session.Leases[leaseId] = DateTime.UtcNow;
            session.IdleSinceUtc = null;
            _leases[leaseId] = session;
        }
        finally { _gate.Release(); }

        if (staleSession is not null)
            await StopSessionAsync(staleSession);

        if (session is null || !await WaitForPlaylistAsync(session, TimeSpan.FromSeconds(18), cancellationToken))
        {
            await ReleaseLeaseAsync(leaseId);
            var detail = session is not null && !string.IsNullOrWhiteSpace(session.LastError)
                ? " تفاصيل FFmpeg: " + session.LastError
                : "";
            return new(false, null, channel.Id, channel.Name, null,
                "لم يبدأ المصدر بإنتاج مقاطع HLS خلال المهلة المحددة." + detail);
        }

        return new(true, leaseId, channel.Id, channel.Name,
            "/api/iptv/stream/" + Uri.EscapeDataString(channel.Id) + "/index.m3u8",
            "بدأ البث المحلي للقناة.");
    }

    public bool Heartbeat(string leaseId)
    {
        if (!_leases.TryGetValue(leaseId, out var session)) return false;
        if (!session.Leases.ContainsKey(leaseId)) return false;
        session.Leases[leaseId] = DateTime.UtcNow;
        session.IdleSinceUtc = null;
        return true;
    }

    public async Task<bool> ReleaseLeaseAsync(string leaseId)
    {
        if (!_leases.TryRemove(leaseId, out var session)) return false;
        session.Leases.TryRemove(leaseId, out _);
        if (session.Leases.IsEmpty)
            session.IdleSinceUtc = DateTime.UtcNow;
        await Task.CompletedTask;
        return true;
    }

    public bool TryGetStreamFile(string channelId, string fileName, out string filePath, out string contentType)
    {
        filePath = "";
        contentType = "";
        if (!Regex.IsMatch(fileName, @"^(index\.m3u8|segment_\d{1,12}\.ts)$", RegexOptions.IgnoreCase))
            return false;
        if (!_sessions.TryGetValue(channelId, out var session) || !IsRunning(session.Process))
            return false;

        var fullPath = Path.GetFullPath(Path.Combine(session.DirectoryPath, fileName));
        var root = Path.GetFullPath(session.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            return false;

        filePath = fullPath;
        contentType = fileName.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            ? "application/vnd.apple.mpegurl"
            : "video/mp2t";
        return true;
    }

    public IptvRelayStatus GetStatus()
    {
        var sessions = _sessions.Values.ToArray();
        return new IptvRelayStatus(
            sessions.Count(x => IsRunning(x.Process)),
            sessions.Sum(x => x.Leases.Count),
            Volatile.Read(ref _maximumConcurrentChannels),
            Volatile.Read(ref _idleStopSeconds));
    }

    public int GetViewerCount(string channelId) =>
        _sessions.TryGetValue(channelId, out var session) ? session.Leases.Count : 0;

    public bool IsChannelRunning(string channelId) =>
        _sessions.TryGetValue(channelId, out var session) && IsRunning(session.Process);

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return IsPublicAddress(address.MapToIPv4());

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] is 0 or 10 or 127 || b[0] >= 224) return false;
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return false;
            if (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] <= 2))) return false;
            if (b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            return true;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            // Accept only global-unicast 2000::/3 and reject documentation space.
            return (b[0] & 0xE0) == 0x20 &&
                !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8);
        }

        return false;
    }

    private static async Task<bool> IsSafePublicSourceAsync(string sourceUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        if (IPAddress.TryParse(uri.DnsSafeHost, out var literal))
            return IsPublicAddress(literal);

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken);
            return addresses.Length > 0 && addresses.All(IsPublicAddress);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return false;
        }
    }

    private ProcessStartInfo CreateStartInfo(string ffmpeg, string sourceUrl, string outputDirectory)
    {
        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            CreateNoWindow = true,
            WorkingDirectory = outputDirectory
        };

        var segmentPattern = Path.Combine(outputDirectory, "segment_%06d.ts");
        var outputPlaylist = Path.Combine(outputDirectory, "index.m3u8");
        var args = new[]
        {
            "-y", "-nostdin", "-hide_banner", "-loglevel", "warning",
            "-protocol_whitelist", "http,https,tcp,tls",
            "-rw_timeout", "15000000",
            "-i", sourceUrl,
            "-map", "0:v:0?", "-map", "0:a:0?",
            "-c", "copy",
            "-f", "hls",
            "-hls_time", "2",
            "-hls_list_size", "8",
            "-hls_delete_threshold", "2",
            "-hls_flags", "delete_segments+append_list+omit_endlist+independent_segments",
            "-hls_segment_filename", segmentPattern,
            outputPlaylist
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private string? ResolveFfmpeg()
    {
        if (!string.IsNullOrWhiteSpace(_configuredFfmpeg) && File.Exists(_configuredFfmpeg))
            return Path.GetFullPath(_configuredFfmpeg);

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ALOSTORA_FFMPEG_PATH")))
        {
            var configured = Environment.GetEnvironmentVariable("ALOSTORA_FFMPEG_PATH");
            if (File.Exists(configured)) return Path.GetFullPath(configured!);
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "ffmpeg.exe", "ffmpeg" })
            {
                var candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool IsRunning(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }
    }

    private static async Task<bool> WaitForPlaylistAsync(RelaySession session, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var playlistPath = Path.Combine(session.DirectoryPath, "index.m3u8");
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !cancellationToken.IsCancellationRequested)
        {
            if (!IsRunning(session.Process)) return false;
            try
            {
                if (File.Exists(playlistPath))
                {
                    var content = await File.ReadAllTextAsync(playlistPath, cancellationToken);
                    var segment = Regex.Match(content, @"(?m)^(segment_\d{1,12}\.ts)$");
                    if (content.Contains("#EXTINF:", StringComparison.Ordinal) && segment.Success &&
                        File.Exists(Path.Combine(session.DirectoryPath, segment.Groups[1].Value)))
                        return true;
                }
            }
            catch (IOException) { }
            await Task.Delay(250, cancellationToken);
        }
        return false;
    }

    private static async Task DrainErrorsAsync(RelaySession session)
    {
        try
        {
            while (await session.Process.StandardError.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                session.LastError = line.Length > 1000 ? line[^1000..] : line;
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private async Task CleanupLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            var toStop = new List<RelaySession>();
            var now = DateTime.UtcNow;
            var idleStopDelay = TimeSpan.FromSeconds(Volatile.Read(ref _idleStopSeconds));

            await _gate.WaitAsync(cancellationToken);
            try
            {
                foreach (var pair in _sessions.ToArray())
                {
                    var session = pair.Value;
                    foreach (var lease in session.Leases.ToArray())
                    {
                        if (now - lease.Value <= _leaseTimeout) continue;
                        if (session.Leases.TryRemove(lease.Key, out _))
                            _leases.TryRemove(lease.Key, out _);
                    }

                    if (!IsRunning(session.Process) ||
                        (session.Leases.IsEmpty &&
                         (session.IdleSinceUtc ??= now) + idleStopDelay <= now))
                    {
                        _sessions.TryRemove(pair.Key, out _);
                        toStop.Add(session);
                    }
                    else if (!session.Leases.IsEmpty)
                    {
                        session.IdleSinceUtc = null;
                    }
                }
            }
            finally { _gate.Release(); }

            foreach (var session in toStop)
                await StopSessionAsync(session);
        }
    }

    private static async Task StopSessionAsync(RelaySession session)
    {
        try
        {
            if (!session.Process.HasExited)
            {
                session.Process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await session.Process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { }
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally
        {
            try { session.Process.Dispose(); } catch { }
            try { if (Directory.Exists(session.DirectoryPath)) Directory.Delete(session.DirectoryPath, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
