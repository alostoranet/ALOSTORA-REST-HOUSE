using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Alostora.RestHouse.Tests;

public sealed class BackupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "alostora-backup-" + Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(_root, "resthouse.db");
    private string PostersPath => Path.Combine(_root, "posters");
    private string ArchivePath => Path.Combine(_root, "backup.zip");

    private void CreateDatabase()
    {
        Directory.CreateDirectory(_root);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS BackupProbe (Id INTEGER PRIMARY KEY);";
        command.ExecuteNonQuery();
        Directory.CreateDirectory(PostersPath);
    }

    [Fact]
    public void BackupIncludesLocalAnnouncementConfiguration()
    {
        CreateDatabase();
        const string announcement = "{\"title\":\"تنبيه\",\"message\":\"رسالة محفوظة\",\"isActive\":true}";
        File.WriteAllText(Path.Combine(_root, "announcement.json"), announcement);

        BackupService.CreateArchive(DatabasePath, PostersPath, ArchivePath);

        using var archive = ZipFile.OpenRead(ArchivePath);
        var entry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry("announcement.json"));
        using var reader = new StreamReader(entry.Open());
        Assert.Equal(announcement, reader.ReadToEnd());
    }

    [Fact]
    public void BackupIncludesIptvChannelConfiguration()
    {
        CreateDatabase();
        const string channels = """[{"id":"channel-1","name":"قناة اختبار","sourceUrl":"https://provider.example/live.m3u8"}]""";
        File.WriteAllText(Path.Combine(_root, "iptv-channels.json"), channels);
        const string relaySettings = """{"maximumConcurrentChannels":4,"idleStopSeconds":15}""";
        File.WriteAllText(Path.Combine(_root, "iptv-settings.json"), relaySettings);

        BackupService.CreateArchive(DatabasePath, PostersPath, ArchivePath);

        using var archive = ZipFile.OpenRead(ArchivePath);
        var entry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry("iptv-channels.json"));
        using var reader = new StreamReader(entry.Open());
        Assert.Equal(channels, reader.ReadToEnd());
        var settingsEntry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry("iptv-settings.json"));
        using var settingsReader = new StreamReader(settingsEntry.Open());
        Assert.Equal(relaySettings, settingsReader.ReadToEnd());
    }

    [Fact]
    public void RestoreRestoresIptvChannelConfiguration()
    {
        CreateDatabase();
        const string original = """[{"id":"channel-1","sourceUrl":"https://provider.example/live.m3u8"}]""";
        File.WriteAllText(Path.Combine(_root, "iptv-channels.json"), original);
        const string relaySettings = """{"maximumConcurrentChannels":3,"idleStopSeconds":20}""";
        File.WriteAllText(Path.Combine(_root, "iptv-settings.json"), relaySettings);
        BackupService.CreateArchive(DatabasePath, PostersPath, ArchivePath);
        File.WriteAllText(Path.Combine(_root, "iptv-channels.json"), "[]");
        File.WriteAllText(Path.Combine(_root, "iptv-settings.json"), "{}");

        BackupService.RestoreArchive(DatabasePath, PostersPath, ArchivePath, _root);

        Assert.Equal(original, File.ReadAllText(Path.Combine(_root, "iptv-channels.json")));
        Assert.Equal(relaySettings, File.ReadAllText(Path.Combine(_root, "iptv-settings.json")));
    }

    [Fact]
    public void RestoreRestoresAnnouncementFromBackup()
    {
        CreateDatabase();
        const string original = "{\"title\":\"قبل النسخ\",\"message\":\"النص الأصلي\",\"isActive\":true}";
        File.WriteAllText(Path.Combine(_root, "announcement.json"), original);
        BackupService.CreateArchive(DatabasePath, PostersPath, ArchivePath);
        File.WriteAllText(Path.Combine(_root, "announcement.json"), "{\"title\":\"تغيير مؤقت\"}");

        BackupService.RestoreArchive(DatabasePath, PostersPath, ArchivePath, _root);

        Assert.Equal(original, File.ReadAllText(Path.Combine(_root, "announcement.json")));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }
}
