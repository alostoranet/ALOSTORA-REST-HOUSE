using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alostora.RestHouse;

public sealed record IptvChannel(
    string Id,
    string Name,
    string SourceUrl,
    string? LogoUrl,
    string? Category,
    bool IsEnabled,
    bool IsPublished,
    string SourceType,
    DateTime CreatedUtc,
    DateTime UpdatedUtc);

public sealed record IptvChannelPublicDto(
    string Id,
    string Name,
    string? LogoUrl,
    string? Category);

public sealed record SaveIptvChannelRequest(
    string? Id,
    string Name,
    string SourceUrl,
    string? LogoUrl,
    string? Category,
    bool IsEnabled,
    bool IsPublished);

public sealed record IptvImportRequest(string Content, bool Publish = false);
public sealed record IptvImportResult(int Imported, IReadOnlyList<IptvChannel> Channels);

/// <summary>
/// Stores IPTV channel definitions separately from the media-library database.
/// Source URLs are only returned by administrative methods.
/// </summary>
public sealed class IptvChannelService
{
    public const int MaximumPlaylistCharacters = 5 * 1024 * 1024;
    public const int MaximumChannelsPerImport = 5000;

    private readonly string _path;
    private readonly object _sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public IptvChannelService(string dataRoot)
    {
        Directory.CreateDirectory(dataRoot);
        _path = Path.Combine(dataRoot, "iptv-channels.json");
    }

    public IReadOnlyList<IptvChannel> ListAdmin()
    {
        lock (_sync)
            return ReadAll().OrderBy(x => x.Category).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public IptvChannel? Get(string id)
    {
        lock (_sync)
            return ReadAll().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
    }

    public IReadOnlyList<IptvChannelPublicDto> ListPublished()
    {
        lock (_sync)
        {
            return ReadAll()
                .Where(x => x.IsEnabled && x.IsPublished)
                .OrderBy(x => x.Category)
                .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(x => new IptvChannelPublicDto(x.Id, x.Name,
                    string.IsNullOrWhiteSpace(x.LogoUrl) ? null : "/api/iptv/logos/" + Uri.EscapeDataString(x.Id),
                    x.Category))
                .ToArray();
        }
    }

    public IptvChannel Save(SaveIptvChannelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 120)
            throw new ArgumentException("اسم القناة مطلوب، والحد الأقصى 120 حرفاً.");
        var source = ValidateHttpUrl(request.SourceUrl, "رابط المصدر");
        var logo = NormalizeOptionalUrl(request.LogoUrl, "رابط الشعار");
        var category = NormalizeOptionalText(request.Category, 80);
        var id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N") : request.Id.Trim();
        if (!Regex.IsMatch(id, "^[a-zA-Z0-9_-]{1,80}$"))
            throw new ArgumentException("معرّف القناة غير صالح.");

        lock (_sync)
        {
            var items = ReadAll();
            var existing = items.FirstOrDefault(x => x.Id == id);
            var now = DateTime.UtcNow;
            var channel = new IptvChannel(id, name, source, logo, category,
                request.IsEnabled, request.IsPublished, "manual",
                existing?.CreatedUtc ?? now, now);
            if (existing is null) items.Add(channel);
            else items[items.IndexOf(existing)] = channel;
            WriteAll(items);
            return channel;
        }
    }

    public bool Delete(string id)
    {
        lock (_sync)
        {
            var items = ReadAll();
            var removed = items.RemoveAll(x => x.Id == id) > 0;
            if (removed) WriteAll(items);
            return removed;
        }
    }

    public IptvImportResult ImportM3u(string content, bool publish = false)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("ملف M3U فارغ.");
        if (content.Length > MaximumPlaylistCharacters)
            throw new ArgumentException("حجم قائمة M3U يتجاوز الحد المسموح (5 ميجابايت).");

        var parsed = ParseM3u(content);
        if (parsed.Count > MaximumChannelsPerImport)
            throw new ArgumentException($"عدد القنوات يتجاوز الحد المسموح ({MaximumChannelsPerImport}).");

        lock (_sync)
        {
            var items = ReadAll();
            var imported = new List<IptvChannel>(parsed.Count);
            var now = DateTime.UtcNow;
            foreach (var entry in parsed)
            {
                var channel = new IptvChannel(Guid.NewGuid().ToString("N"), entry.Name, entry.SourceUrl,
                    entry.LogoUrl, entry.Category, true, publish, "m3u", now, now);
                items.Add(channel);
                imported.Add(channel);
            }
            if (imported.Count > 0) WriteAll(items);
            return new IptvImportResult(imported.Count, imported);
        }
    }

    public static IReadOnlyList<ParsedIptvEntry> ParseM3u(string content)
    {
        var result = new List<ParsedIptvEntry>();
        string? pendingName = null;
        string? pendingLogo = null;
        string? pendingCategory = null;

        foreach (var rawLine in content.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = FindMetadataComma(line);
                var metadata = comma >= 0 ? line[..comma] : line;
                var displayName = comma >= 0 ? line[(comma + 1)..].Trim() : string.Empty;
                pendingName = string.IsNullOrWhiteSpace(displayName)
                    ? ReadAttribute(metadata, "tvg-name")
                    : displayName;
                pendingLogo = ReadAttribute(metadata, "tvg-logo");
                pendingCategory = ReadAttribute(metadata, "group-title");
                continue;
            }

            if (line.StartsWith('#')) continue;
            if (Uri.TryCreate(line, UriKind.Absolute, out var uri) &&
                (uri.Scheme is "http" or "https") && !string.IsNullOrWhiteSpace(uri.Host))
            {
                var name = string.IsNullOrWhiteSpace(pendingName) ? uri.Host : pendingName.Trim();
                result.Add(new ParsedIptvEntry(
                    name.Length > 120 ? name[..120] : name,
                    uri.AbsoluteUri,
                    NormalizeOptionalUrl(pendingLogo, "رابط الشعار"),
                    NormalizeOptionalText(pendingCategory, 80)));
                pendingName = pendingLogo = pendingCategory = null;
                if (result.Count > MaximumChannelsPerImport) break;
            }
        }

        return result;
    }

    private static int FindMetadataComma(string line)
    {
        bool quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ',' && !quoted) return i;
        }
        return -1;
    }

    private static string? ReadAttribute(string line, string name)
    {
        var match = Regex.Match(line, "(?:^|\\s)" + Regex.Escape(name) + "=\"(?<value>[^\"]*)\"", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["value"].Value.Trim() : null;
    }

    private static string ValidateHttpUrl(string? value, string label)
    {
        value = (value ?? string.Empty).Trim();
        if (value.Length is < 1 or > 4096 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException($"{label} يجب أن يكون رابط HTTP أو HTTPS صالحاً دون بيانات دخول مضمّنة.");
        return uri.AbsoluteUri;
    }

    private static string? NormalizeOptionalUrl(string? value, string label) =>
        string.IsNullOrWhiteSpace(value) ? null : ValidateHttpUrl(value, label);

    private static string? NormalizeOptionalText(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        if (normalized.Length > maximum) throw new ArgumentException($"النص يتجاوز الحد المسموح ({maximum} حرفاً).");
        return normalized;
    }

    private List<IptvChannel> ReadAll()
    {
        if (!File.Exists(_path)) return new List<IptvChannel>();
        try
        {
            return JsonSerializer.Deserialize<List<IptvChannel>>(File.ReadAllText(_path), JsonOptions) ?? new List<IptvChannel>();
        }
        catch (JsonException ex)
        {
            throw new IOException("ملف إعداد قنوات IPTV تالف؛ لم يتم استبداله حفاظاً على البيانات.", ex);
        }
    }

    private void WriteAll(List<IptvChannel> items)
    {
        var tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(items, JsonOptions), new UTF8Encoding(false));
        File.Move(tempPath, _path, overwrite: true);
    }
}

public sealed record ParsedIptvEntry(string Name, string SourceUrl, string? LogoUrl, string? Category);
