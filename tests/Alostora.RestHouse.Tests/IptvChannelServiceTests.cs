using Alostora.RestHouse;
using Xunit;

namespace Alostora.RestHouse.Tests;

public sealed class IptvChannelServiceTests : IDisposable
{
    private readonly string _root;
    private readonly IptvChannelService _service;

    public IptvChannelServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "alostora-iptv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _service = new IptvChannelService(_root);
    }

    [Fact]
    public void ParsesM3uNamesLogosAndCategories()
    {
        const string playlist = "#EXTM3U\n#EXTINF:-1 tvg-id=\"one\" tvg-logo=\"https://cdn.example/logo.png\" group-title=\"أخبار\",قناة الأخبار\nhttps://stream.example/live/one.m3u8\n";
        var entry = Assert.Single(IptvChannelService.ParseM3u(playlist));

        Assert.Equal("قناة الأخبار", entry.Name);
        Assert.Equal("https://cdn.example/logo.png", entry.LogoUrl);
        Assert.Equal("أخبار", entry.Category);
        Assert.Equal("https://stream.example/live/one.m3u8", entry.SourceUrl);
    }

    [Fact]
    public void ParserSupportsQuotedCommasAndSkipsCommentsAndInvalidSchemes()
    {
        const string playlist = "#EXTM3U\n#EXTINF:-1 tvg-name=\"قناة، خاصة\" group-title=\"عام، منوع\",اسم, إضافي\n#EXTVLCOPT:http-user-agent=Player\nfile:///etc/passwd\nhttps://stream.example/a.ts\n";
        var entry = Assert.Single(IptvChannelService.ParseM3u(playlist));
        Assert.Equal("اسم, إضافي", entry.Name);
        Assert.Equal("عام، منوع", entry.Category);
    }

    [Fact]
    public void PublicListNeverContainsProviderSourceOrLogoUrls()
    {
        _service.Save(new SaveIptvChannelRequest(null, "قناة تجريبية", "https://provider.example/live.m3u8",
            "https://cdn.provider.example/logo.png", "عام", true, true));

        var published = Assert.Single(_service.ListPublished());

        Assert.Equal("قناة تجريبية", published.Name);
        Assert.StartsWith("/api/iptv/logos/", published.LogoUrl);
        Assert.DoesNotContain("provider.example", System.Text.Json.JsonSerializer.Serialize(published));
    }

    [Fact]
    public void DisabledOrUnpublishedChannelsAreNotPublic()
    {
        _service.Save(new SaveIptvChannelRequest(null, "مخفية", "https://provider.example/a", null, null, true, false));
        _service.Save(new SaveIptvChannelRequest(null, "معطلة", "https://provider.example/b", null, null, false, true));
        Assert.Empty(_service.ListPublished());
    }

    [Fact]
    public void RejectsNonHttpSourceAndEmbeddedCredentials()
    {
        Assert.Throws<ArgumentException>(() =>
            _service.Save(new SaveIptvChannelRequest(null, "غير صالح", "file:///tmp/video.ts", null, null, true, true)));
        Assert.Throws<ArgumentException>(() =>
            _service.Save(new SaveIptvChannelRequest(null, "غير صالح", "https://user:pass@example.com/a", null, null, true, true)));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.10.2", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2001:db8::1", false)]
    public void RelayRejectsPrivateAndReservedNetworkAddresses(string address, bool expected)
    {
        Assert.Equal(expected, IptvRelayService.IsPublicAddress(System.Net.IPAddress.Parse(address)));
    }

    [Fact]
    public void RelaySettingsPersistAcrossServiceRestart()
    {
        var settingsPath = Path.Combine(_root, "iptv-settings.json");
        var relay = new IptvRelayService(_service, null, Path.Combine(_root, "streams"), settingsPath: settingsPath);
        relay.UpdateSettings(4, 25);

        var restarted = new IptvRelayService(_service, null, Path.Combine(_root, "streams"), settingsPath: settingsPath);

        Assert.Equal(new IptvRelaySettings(4, 25), restarted.GetSettings());
    }

    [Fact]
    public void RelaySettingsRejectOutOfRangeValues()
    {
        var relay = new IptvRelayService(_service, null, Path.Combine(_root, "streams"));
        Assert.Throws<ArgumentOutOfRangeException>(() => relay.UpdateSettings(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => relay.UpdateSettings(2, 301));
    }

    [Fact]
    public void ImportStoresChannelsSeparatelyAndCanKeepThemUnpublished()
    {
        const string playlist = "#EXTM3U\n#EXTINF:-1 group-title=\"رياضة\",قناة الرياضة\nhttps://stream.example/sport/index.m3u8\n";
        var imported = _service.ImportM3u(playlist);

        Assert.Equal(1, imported.Imported);
        Assert.Single(_service.ListAdmin());
        Assert.Empty(_service.ListPublished());
        Assert.True(File.Exists(Path.Combine(_root, "iptv-channels.json")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }
}
