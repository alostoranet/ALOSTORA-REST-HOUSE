using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;

namespace Alostora.RestHouse;

public sealed record IptvLogoFile(string Path, string ContentType);

/// <summary>
/// Proxies and caches channel logos locally so customer devices never request provider/CDN URLs.
/// Redirects, private addresses, oversized files, and non-image payloads are rejected.
/// </summary>
public sealed class IptvLogoService
{
    private const int MaximumLogoBytes = 1024 * 1024;
    private readonly IptvChannelService _channels;
    private readonly string _cacheRoot;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _logoLocks = new(StringComparer.Ordinal);

    public IptvLogoService(IptvChannelService channels, string cacheDirectory)
    {
        _channels = channels;
        _cacheRoot = Path.GetFullPath(cacheDirectory);
        Directory.CreateDirectory(_cacheRoot);
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    public async Task<IptvLogoFile?> GetLogoAsync(string channelId, CancellationToken cancellationToken)
    {
        var channel = _channels.Get(channelId);
        if (channel is null || !channel.IsEnabled || !channel.IsPublished || string.IsNullOrWhiteSpace(channel.LogoUrl) ||
            !Uri.TryCreate(channel.LogoUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            return null;

        if (!await IsPublicHostAsync(uri, cancellationToken)) return null;

        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(channel.LogoUrl))).ToLowerInvariant()[..16];
        var cachedPath = Path.Combine(_cacheRoot, channel.Id + "-" + key + ".img");
        var logoLock = _logoLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await logoLock.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(cachedPath))
            {
                var cachedBytes = await File.ReadAllBytesAsync(cachedPath, cancellationToken);
                var cachedType = DetectImageType(cachedBytes);
                if (cachedType is not null) return new IptvLogoFile(cachedPath, cachedType);
                try { File.Delete(cachedPath); } catch { }
            }

            try
            {
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaximumLogoBytes)
                    return null;

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (mediaType is null || !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    return null;

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var memory = new MemoryStream();
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    if (memory.Length + read > MaximumLogoBytes) return null;
                    memory.Write(buffer, 0, read);
                }

                var bytes = memory.ToArray();
                var detectedType = DetectImageType(bytes);
                if (detectedType is null) return null;

                var tempPath = cachedPath + ".tmp";
                await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken);
                File.Move(tempPath, cachedPath, overwrite: true);
                return new IptvLogoFile(cachedPath, detectedType);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        finally { logoLock.Release(); }
    }

    private static async Task<bool> IsPublicHostAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(uri.DnsSafeHost, out var address))
            return IptvRelayService.IsPublicAddress(address);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken);
            return addresses.Length > 0 && addresses.All(IptvRelayService.IsPublicAddress);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return false;
        }
    }

    private static string? DetectImageType(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 && (System.Text.Encoding.ASCII.GetString(bytes, 0, 6) is "GIF87a" or "GIF89a"))
            return "image/gif";
        if (bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" &&
            System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP")
            return "image/webp";
        return null;
    }
}
