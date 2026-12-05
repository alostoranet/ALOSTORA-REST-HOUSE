using System.IO;
using System.Text.Json;

namespace Alostora.RestHouse;

public sealed record LiveSection(string Id, string Name, int SortOrder, bool IsEnabled = true, DateTime UpdatedAtUtc = default);

public sealed class LiveSectionService
{
    private readonly string _path;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public LiveSectionService(string root)
    {
        Directory.CreateDirectory(root);
        _path = Path.Combine(Path.GetFullPath(root), "live-sections.json");
    }

    public IReadOnlyList<LiveSection> List(bool enabledOnly = false)
    {
        lock (_gate) return LoadLocked().Where(x => !enabledOnly || x.IsEnabled).OrderBy(x => x.SortOrder).ThenBy(x => x.Name).ToArray();
    }

    public LiveSection Save(string? id, string name, bool isEnabled = true)
    {
        name = (name ?? "").Trim();
        if (name.Length is < 1 or > 80) throw new ArgumentException("اسم القسم يجب أن يكون بين حرف واحد و80 حرفاً.");
        lock (_gate)
        {
            var rows = LoadLocked();
            var index = string.IsNullOrWhiteSpace(id) ? -1 : rows.FindIndex(x => x.Id == id);
            var old = index >= 0 ? rows[index] : null;
            var duplicate = rows.Any(x => x.Id != old?.Id && string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase));
            if (duplicate) throw new ArgumentException("يوجد قسم بالاسم نفسه.");
            var item = new LiveSection(old?.Id ?? Guid.NewGuid().ToString("N"), name,
                old?.SortOrder ?? (rows.Count == 0 ? 1 : rows.Max(x => x.SortOrder) + 1), isEnabled, DateTime.UtcNow);
            if (index < 0) rows.Add(item); else rows[index] = item;
            SaveLocked(rows);
            return item;
        }
    }

    public bool Delete(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return false;
        lock (_gate)
        {
            var rows = LoadLocked();
            var removed = rows.RemoveAll(x => x.Id == id) > 0;
            if (removed) SaveLocked(rows);
            return removed;
        }
    }

    private List<LiveSection> LoadLocked()
    {
        try
        {
            if (!File.Exists(_path)) return new();
            return (JsonSerializer.Deserialize<List<LiveSection>>(File.ReadAllText(_path), Options) ?? new())
                .Where(x => Guid.TryParseExact(x.Id, "N", out _) && !string.IsNullOrWhiteSpace(x.Name) && x.Name.Length <= 80 && x.SortOrder > 0)
                .ToList();
        }
        catch { return new(); }
    }

    private void SaveLocked(List<LiveSection> rows)
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(rows, Options));
        File.Move(temporary, _path, overwrite: true);
    }
}
