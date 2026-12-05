using System.IO;

namespace Alostora.RestHouse;

/// <summary>Stores uploaded artwork for live channels and sections inside the application data folder.</summary>
public sealed class LiveCoverStorageService
{
    public const long MaximumImageBytes = 5L * 1024 * 1024;
    private readonly string _root;

    public LiveCoverStorageService(string applicationRoot)
    {
        _root = Path.Combine(Path.GetFullPath(applicationRoot), "LiveCovers");
        Directory.CreateDirectory(_root);
    }

    public string Save(string kind, string id, Stream source, string originalFileName)
    {
        if (kind is not ("channel" or "section")) throw new ArgumentException("نوع الغلاف غير صالح.");
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("معرّف العنصر غير صالح.");
        ArgumentNullException.ThrowIfNull(source);
        var extension = Path.GetExtension(originalFileName ?? "").ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".webp"))
            throw new ArgumentException("الصيغ المدعومة: JPG وPNG وWebP فقط.");

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaximumImageBytes)
                throw new ArgumentException("حجم الغلاف يجب ألا يتجاوز 5 ميجابايت.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        if (!HasValidSignature(bytes, extension))
            throw new ArgumentException("محتوى الصورة لا يطابق امتدادها. اختر صورة سليمة.");
        var directory = Path.Combine(_root, kind);
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, id + extension);
        foreach (var old in Directory.EnumerateFiles(directory, id + ".*"))
            if (!string.Equals(old, target, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
        var temporary = target + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, target, overwrite: true);
        return extension;
    }

    public bool TryGet(string kind, string id, out string path, out string contentType)
    {
        path = ""; contentType = "application/octet-stream";
        if (kind is not ("channel" or "section") || !Guid.TryParseExact(id, "N", out _)) return false;
        var directory = Path.Combine(_root, kind);
        foreach (var extension in new[] { ".jpg", ".jpeg", ".png", ".webp" })
        {
            var candidate = Path.Combine(directory, id + extension);
            if (!File.Exists(candidate)) continue;
            path = candidate;
            contentType = extension switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            return true;
        }
        return false;
    }

    private static bool HasValidSignature(byte[] bytes, string extension)
    {
        if (extension is ".jpg" or ".jpeg")
            return bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        if (extension == ".png")
            return bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        if (extension == ".webp")
            return bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                   bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8);
        return false;
    }
}
