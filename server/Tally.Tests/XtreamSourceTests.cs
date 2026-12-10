using System.Net;
using System.Web;
using Jellyfin.Plugin.Tally;
using Jellyfin.Plugin.Tally.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tally.Tests;

public class XtreamSourceTests
{
    private sealed class Provider : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, string> Answers { get; } = new()
        {
            ["account"] = """{"user_info":{"auth":1,"status":"Active","max_connections":"1","allowed_output_formats":["ts","m3u8"]}}""",
            ["get_live_categories"] = """[{"category_id":7,"category_name":"Sports"}]""",
            ["get_live_streams"] = """
                [null, {"stream_id":{}}, {"stream_id":"../42","name":"Invalid"},
                 {"stream_id":"42","name":"Stadium HD","category_id":"7","epg_channel_id":"stadium"},
                 {"stream_id":42,"name":"Duplicate row"},
                 {"stream_id":84,"name":"Deportes","stream_icon":"https://cdn.example/logos/abc%2F12%3F%26.png"}]
                """,
            ["guide"] = """
                <tv><channel id="stadium"><icon src="https://cdn.example/icon.png"/></channel>
                <programme channel="stadium" start="20261210150000 +0000" stop="20261210180000 +0000">
                <title>Game Day</title><icon src="https://cdn.example/icon?password=abc%2F12%3F%26"/></programme></tv>
                """
        };

        public HttpStatusCode MissingStatus { get; set; } = HttpStatusCode.NotFound;

        public List<(string Action, Uri Uri)> Seen { get; } = new();
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var query = HttpUtility.ParseQueryString(uri.Query);
            var action = uri.AbsolutePath.EndsWith("player_api.php", StringComparison.Ordinal)
                ? query["action"] ?? "account" : "guide";
            Seen.Add((action, uri));
            return Task.FromResult(Answers.TryGetValue(action, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(MissingStatus));
        }
    }

    private readonly Provider _provider = new();
    private readonly SourceDefinition _source = new()
    {
        Name = "Sports provider",
        Kind = SourceKind.Xtream,
        XtreamServerUrl = "https://provider.example:8443/iptv/player_api.php",
        XtreamUsername = "fan+one",
        XtreamPassword = "abc/12?&"
    };

    private Task<SourceSnapshot> Refresh(CancellationToken ct = default)
        => new XtreamSourceAdapter(_source, _provider, NullLogger.Instance).RefreshAsync(ct);

    [Fact]
    public async Task Reads_native_live_channels_categories_and_guide_and_encodes_credentials()
    {
        var snapshot = await Refresh();
        Assert.Null(snapshot.Error);
        Assert.Equal(2, snapshot.Channels.Count);
        var stadium = snapshot.Channels[0];
        Assert.Equal("Stadium HD", stadium.Name);
        Assert.Equal("Sports", stadium.Group);
        Assert.Equal("stadium", stadium.TvgId);
        Assert.Equal("https://cdn.example/icon.png", stadium.LogoUrl);
        Assert.Equal(SourceKind.Xtream, stadium.SourceKind);
        Assert.True(stadium.XtreamSingleConnection);
        Assert.Equal("https://provider.example:8443/iptv/live/fan%2Bone/abc%2F12%3F%26/42.m3u8", stadium.StreamUrl);
        var programme = Assert.Single(snapshot.ProgrammesByTvgId["stadium"]);
        Assert.Equal("Game Day", programme.Title);
        Assert.Null(programme.IconUrl);
        Assert.Equal("Live", snapshot.Channels[1].Group);
        Assert.Equal("es", snapshot.Channels[1].Language);
        Assert.Empty(snapshot.Channels[1].LogoUrl);

        Assert.Equal(4, _provider.Seen.Count);
        foreach (var (action, uri) in _provider.Seen)
        {
            Assert.Equal(action == "guide" ? "/iptv/xmltv.php" : "/iptv/player_api.php", uri.AbsolutePath);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal(_source.XtreamUsername, query["username"]);
            Assert.Equal(_source.XtreamPassword, query["password"]);
        }
    }

    [Fact]
    public async Task Authenticated_trial_accounts_can_watch_live_channels()
    {
        _provider.Answers["account"] = """{"user_info":{"auth":1,"status":"Trial","is_trial":"1","allowed_output_formats":["m3u8","ts"]}}""";
        var snapshot = await Refresh();
        Assert.Null(snapshot.Error);
        Assert.Equal(2, snapshot.Channels.Count);
    }

    [Theory]
    [InlineData("", """["ts","m3u8"]""", "m3u8")]
    [InlineData("m3u8", """["ts","m3u8"]""", "m3u8")]
    [InlineData("ts", """["ts","m3u8"]""", "ts")]
    [InlineData("ts", """["hls"]""", "m3u8")]
    [InlineData("m3u8", """["mpegts"]""", "ts")]
    [InlineData("ts", null, "ts")]
    [InlineData("m3u8", null, "m3u8")]
    [InlineData("", null, "m3u8")]
    public async Task Preferred_live_format_respects_the_account_formats(string preference, string? advertised, string expected)
    {
        _source.XtreamOutputFormat = preference;
        var formats = advertised == null ? "" : ",\"allowed_output_formats\":" + advertised;
        _provider.Answers["account"] = "{\"user_info\":{\"auth\":1" + formats + "}}";
        var snapshot = await Refresh();
        Assert.Null(snapshot.Error);
        Assert.Equal(2, snapshot.Channels.Count);
        Assert.All(snapshot.Channels, channel => Assert.EndsWith("." + expected, channel.StreamUrl));
    }

    [Fact]
    public async Task Ts_only_accounts_work_without_categories_or_guide()
    {
        _source.XtreamServerUrl = "https://provider.example";
        _provider.Answers["account"] = """{"user_info":{"auth":"1","max_connections":1,"allowed_output_formats":["ts"]}}""";
        _provider.Answers.Remove("get_live_categories");
        _provider.Answers.Remove("guide");
        var snapshot = await Refresh();
        Assert.Null(snapshot.Error);
        Assert.Equal(2, snapshot.Channels.Count);
        Assert.All(snapshot.Channels, channel =>
        {
            Assert.StartsWith("https://provider.example/live/", channel.StreamUrl);
            Assert.True(channel.IsContinuousTs);
            Assert.True(channel.XtreamSingleConnection);
            Assert.Equal("Live", channel.Group);
        });
        Assert.Empty(snapshot.ProgrammesByTvgId);
    }

    [Fact]
    public async Task An_empty_authenticated_lineup_clears_channels_without_fetching_the_guide()
    {
        _provider.Answers["get_live_streams"] = "[]";
        var snapshot = await Refresh();
        Assert.Null(snapshot.Error);
        Assert.Empty(snapshot.Channels);
        Assert.DoesNotContain(_provider.Seen, request => request.Action == "guide");
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Refresh(stopped.Token));
    }

    [Theory]
    [InlineData("account", """{"user_info":{"auth":"0","message":"abc/12?&"}}""")]
    [InlineData("account", """{"user_info":{"status":"Expired","auth":1}}""")]
    [InlineData("account", """{"user_info":{"auth":1,"allowed_output_formats":["rtmp"]}}""")]
    [InlineData("account", "<html>abc/12?&</html>")]
    [InlineData("get_live_streams", """{"user_info":{"auth":0}}""")]
    [InlineData("get_live_streams", """[{"error":"Unusable rows"}]""")]
    public async Task Rejects_failed_account_or_bad_channel_list_without_exposing_credentials(string action, string body)
    {
        _provider.Answers[action] = body;
        var snapshot = await Refresh();
        Assert.NotNull(snapshot.Error);
        Assert.DoesNotContain(_source.XtreamPassword, snapshot.Error);
        Assert.DoesNotContain(_source.XtreamUsername, snapshot.Error);
        Assert.Empty(snapshot.Channels);
        Assert.DoesNotContain(_provider.Seen, request => request.Action == "guide");
    }

    private SourceManager Manager(params SourceDefinition[] sources) => new(_provider, NullLogger<SourceManager>.Instance)
    {
        DefinitionsOverride = () => sources
    };

    [Theory]
    [InlineData("auth")]
    [InlineData("status")]
    [InlineData("format")]
    [InlineData("streamAuth")]
    [InlineData("http")]
    [InlineData("empty")]
    public async Task Definitive_provider_answers_evict_the_cached_lineup(string cause)
    {
        var manager = Manager(_source);
        await manager.RefreshAsync(default);
        Assert.Equal(2, manager.GetChannels().Count);
        var account = _provider.Answers["account"];
        _provider.Answers.Remove("account");
        await manager.RefreshAsync(default);
        Assert.Equal(2, manager.GetChannels().Count);
        Assert.True(manager.SourceErrors.ContainsKey(_source.Name));

        _provider.Answers["account"] = account;
        switch (cause)
        {
            case "auth": _provider.Answers["account"] = """{"user_info":{"auth":0}}"""; break;
            case "status": _provider.Answers["account"] = """{"user_info":{"auth":1,"status":"Disabled"}}"""; break;
            case "format": _provider.Answers["account"] = """{"user_info":{"auth":1,"allowed_output_formats":["rtmp"]}}"""; break;
            case "streamAuth": _provider.Answers["get_live_streams"] = """{"user_info":{"auth":0}}"""; break;
            case "http":
                _provider.Answers.Remove("get_live_streams");
                _provider.MissingStatus = HttpStatusCode.Unauthorized;
                break;
            case "empty": _provider.Answers["get_live_streams"] = "[]"; break;
        }

        await manager.RefreshAsync(default);
        Assert.Empty(manager.GetChannels());
        _provider.Answers.Remove("account");
        _provider.MissingStatus = HttpStatusCode.ServiceUnavailable;
        await manager.RefreshAsync(default);
        Assert.Empty(manager.GetChannels());
    }

    [Theory]
    [InlineData("server")]
    [InlineData("username")]
    [InlineData("password")]
    [InlineData("id")]
    [InlineData("removed")]
    public async Task Editing_or_removing_an_account_invalidates_its_previous_channels(string change)
    {
        var manager = Manager(_source);
        await manager.RefreshAsync(default);
        Assert.Equal(2, manager.GetChannels().Count);
        switch (change)
        {
            case "server": _source.XtreamServerUrl = "https://other.example"; break;
            case "username": _source.XtreamUsername = "replacement"; break;
            case "password": _source.XtreamPassword = "replacement"; break;
            case "id": _source.Id = Guid.NewGuid(); break;
            case "removed":
                manager.DefinitionsOverride = () => Array.Empty<SourceDefinition>();
                await manager.RefreshAsync(default);
                Assert.Empty(manager.GetChannels());
                manager.DefinitionsOverride = () => new[] { _source };
                break;
        }

        _provider.Answers.Remove("account");
        await manager.RefreshAsync(default);
        Assert.Empty(manager.GetChannels());
    }

    [Fact]
    public async Task Accounts_with_the_same_display_name_keep_their_own_playback_urls()
    {
        var second = new SourceDefinition
        {
            Kind = SourceKind.Xtream,
            Name = _source.Name,
            XtreamServerUrl = "https://second.example",
            XtreamUsername = "second",
            XtreamPassword = "other-secret"
        };
        var manager = Manager(_source, second);
        await manager.RefreshAsync(default);
        var channels = manager.GetChannels();
        Assert.Equal(4, channels.Count);
        Assert.Equal(2, channels.Count(c => c.SourceId == _source.Id.ToString("N") && c.StreamUrl.StartsWith("https://provider.example:8443/")));
        Assert.Equal(2, channels.Count(c => c.SourceId == second.Id.ToString("N") && c.StreamUrl.StartsWith("https://second.example/live/second/")));
    }

    [Theory]
    [InlineData("file:///etc/example", "test")]
    [InlineData("https://provider.example?foo=1", "test")]
    [InlineData("https://someone@provider.example", "test")]
    [InlineData("https://provider.example", "..")]
    [InlineData("https://provider.example", " ")]
    public async Task Rejects_unusable_configuration_before_contacting_the_provider(string server, string password)
    {
        _source.XtreamServerUrl = server;
        _source.XtreamPassword = password;
        Assert.NotNull((await Refresh()).Error);
        Assert.Empty(_provider.Seen);
    }
}
