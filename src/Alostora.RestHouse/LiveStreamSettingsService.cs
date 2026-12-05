using System.IO;
using System.Text.Json;

namespace Alostora.RestHouse;

public sealed record LiveChannel(
    string Id,
    string Name,
    string Url,
    bool IsEnabled = true,
    DateTime UpdatedAtUtc = default,
    string? SectionId = null);

/// <summary>
/// Stores live-channel source URLs locally, separately from the rest-house catalog database.
/// Source URLs are intended for server-side use only and must never be returned to viewers.
/// </summary>
public sealed class LiveStreamSettingsService
{
    private static readonly HashSet<string> SupportedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        Uri.UriSchemeHttp,
        Uri.UriSchemeHttps,
        "rtsp",
        "rtsps",
        "rtmp",
        "rtmps",
        "udp",
        "tcp",
        "srt"
    };

    private readonly string _path;
    private readonly object _sync = new();
    private List<LiveChannel> _channels;

    public LiveStreamSettingsService(string root)
    {
        Directory.CreateDirectory(root);
        _path = Path.Combine(Path.GetFullPath(root), "live-channels.json");
        _channels = LoadFromDisk();
    }

    public IReadOnlyList<LiveChannel> List(bool enabledOnly = false)
    {
        lock (_sync)
        {
            var result = _channels
                .Where(x => !enabledOnly || x.IsEnabled)
                .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            return result;
        }
    }

    public LiveChannel? Find(string id)
    {
        if (!IsValidId(id)) return null;
        lock (_sync) return _channels.FirstOrDefault(x => x.Id == id);
    }

    public LiveChannel Save(string? id, string name, string url, bool isEnabled, string? sectionId = null)
    {
        name = (name ?? string.Empty).Trim();
        url = (url ?? string.Empty).Trim();

        if (name.Length is < 1 or > 100)
            throw new ArgumentException("اسم القناة يجب أن يكون بين حرف واحد و100 حرف.", nameof(name));
        if (!TryValidateUrl(url, out var error))
            throw new ArgumentException(error, nameof(url));

        lock (_sync)
        {
            var existing = string.IsNullOrWhiteSpace(id) ? null : _channels.FirstOrDefault(x => x.Id == id);
            var channel = new LiveChannel(
                existing?.Id ?? Guid.NewGuid().ToString("N"),
                name,
                url,
                isEnabled,
                DateTime.UtcNow,
                string.IsNullOrWhiteSpace(sectionId) ? null : sectionId.Trim());

            if (existing is null) _channels.Add(channel);
            else _channels[_channels.FindIndex(x => x.Id == existing.Id)] = channel;

            Persist();
            return channel;
        }
    }

    public bool Delete(string id)
    {
        if (!IsValidId(id)) return false;
        lock (_sync)
        {
            var removed = _channels.RemoveAll(x => x.Id == id) > 0;
            if (removed) Persist();
            return removed;
        }
    }

    public static bool TryValidateUrl(string? value, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            !SupportedSchemes.Contains(uri.Scheme) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "رابط المصدر غير صالح أو أن نوعه غير مدعوم. الصيغ المدعومة: HTTP(S)، RTSP(S)، RTMP(S)، UDP، TCP، SRT.";
            return false;
        }

        return true;
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) &&
        id.Length == 32 &&
        Guid.TryParseExact(id, "N", out _);

    private List<LiveChannel> LoadFromDisk()
    {
        if (!File.Exists(_path)) return new List<LiveChannel>();
        try
        {
            var loaded = JsonSerializer.Deserialize<List<LiveChannel>>(File.ReadAllText(_path));
            return loaded?
                .Where(x => IsValidId(x.Id) && !string.IsNullOrWhiteSpace(x.Name) &&
                    x.Name.Length <= 100 && TryValidateUrl(x.Url, out _))
                .ToList() ?? new List<LiveChannel>();
        }
        catch
        {
            return new List<LiveChannel>();
        }
    }

    private void Persist()
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_channels,
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, _path, overwrite: true);
    }
}
