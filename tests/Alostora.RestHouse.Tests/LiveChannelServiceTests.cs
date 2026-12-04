using Alostora.RestHouse;
using Xunit;

namespace Alostora.RestHouse.Tests;

public sealed class LiveChannelServiceTests : IDisposable
{
    private readonly string _root;
    private readonly LiveChannelService _service;

    public LiveChannelServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "alostora-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _service = new LiveChannelService(_root);
    }

    [Fact]
    public void SavesAndReloadsMultipleChannelsIndependently()
    {
        var first = _service.Save(new LiveChannelRequest(null, "قناة الأخبار", "أخبار", "https://example.com/news.m3u8", null, true));
        var second = _service.Save(new LiveChannelRequest(null, "قناة الرياضة", "رياضة", "https://example.com/sport.m3u8", "https://example.com/logo.png", true));

        var reloaded = new LiveChannelService(_root);
        Assert.Equal(2, reloaded.List().Length);
        Assert.Contains(reloaded.List(), x => x.Id == first.Id && x.Name == "قناة الأخبار");
        Assert.Contains(reloaded.List(), x => x.Id == second.Id && x.LogoUrl == "https://example.com/logo.png");
        Assert.Equal(2, reloaded.List(enabledOnly: true).Length);
    }

    [Fact]
    public void DisabledChannelsAreNotReturnedToCustomers()
    {
        _service.Save(new LiveChannelRequest(null, "قناة مخفية", "عام", "https://example.com/hidden.mp4", null, false));
        Assert.Empty(_service.List(enabledOnly: true));
        Assert.Single(_service.List());
    }

    [Fact]
    public void UpdatingChannelKeepsItsIdentity()
    {
        var saved = _service.Save(new LiveChannelRequest(null, "اسم أول", "عام", "https://example.com/one.mp4", null));
        var updated = _service.Save(new LiveChannelRequest(saved.Id, "اسم جديد", "رياضة", "https://example.com/two.mp4", null));
        Assert.Equal(saved.Id, updated.Id);
        Assert.Equal("اسم جديد", Assert.Single(_service.List()).Name);
    }

    [Fact]
    public void RejectsInvalidSchemesAndMissingNames()
    {
        Assert.Throws<ArgumentException>(() => _service.Save(new LiveChannelRequest(null, "قناة", "عام", "javascript:alert(1)", null)));
        Assert.Throws<ArgumentException>(() => _service.Save(new LiveChannelRequest(null, " ", "عام", "https://example.com/live.m3u8", null)));
    }

    [Theory]
    [InlineData("https://example.com/live.m3u8")]
    [InlineData("http://example.com/live.ts")]
    [InlineData("rtsp://192.168.1.20:554/live")]
    [InlineData("rtmp://stream.example.com/live/channel")]
    [InlineData("udp://239.1.1.10:1234")]
    [InlineData("srt://stream.example.com:9000")]
    public void AcceptsCommonFfmpegLiveSourceProtocols(string url)
    {
        var saved = _service.Save(new LiveChannelRequest(null, "قناة اختبار", "اختبار", url, null));
        Assert.Equal(new Uri(url).AbsoluteUri, saved.Url);
    }

    [Fact]
    public void ImportsM3uChannelsWithNamesGroupsAndLogos()
    {
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-name=\"Al Jazeera\" tvg-logo=\"https://example.com/logo.png\" group-title=\"News\",Al Jazeera HD\n" +
            "https://example.com/live.m3u8\n" +
            "#EXTINF:-1 group-title=\"Sports\",Sports One\n" +
            "https://example.com/sports.ts\n";

        var result = _service.ImportM3u(playlist);

        Assert.Equal(2, result.Imported);
        Assert.Equal(0, result.Skipped);
        Assert.Contains("News", result.Categories);
        Assert.Contains("Sports", result.Categories);
        Assert.Contains(_service.List(), x => x.Name == "Al Jazeera HD" && x.Category == "News" && x.LogoUrl == "https://example.com/logo.png");
        Assert.Contains(_service.List(), x => x.Name == "Sports One" && x.Category == "Sports");
    }

    [Fact]
    public void RejectsEmptyOrUnusableM3uPlaylist()
    {
        Assert.Throws<ArgumentException>(() => _service.ImportM3u(""));
        var invalid = _service.ImportM3u("#EXTM3U\n#EXTINF:-1,Bad\nfile:///etc/passwd\n");
        Assert.Equal(0, invalid.Imported);
        Assert.Equal(1, invalid.Skipped);
    }

    [Fact]
    public void DeleteRemovesOnlyTheSelectedChannel()
    {
        var first = _service.Save(new LiveChannelRequest(null, "الأولى", "عام", "https://example.com/1.mp4", null));
        var second = _service.Save(new LiveChannelRequest(null, "الثانية", "عام", "https://example.com/2.mp4", null));
        Assert.True(_service.Delete(first.Id));
        Assert.False(_service.Delete(first.Id));
        Assert.Equal(second.Id, Assert.Single(_service.List()).Id);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { }
    }
}
