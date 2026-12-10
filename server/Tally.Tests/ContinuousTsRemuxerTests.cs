using System.Net;
using Jellyfin.Plugin.Tally.Live;
using Jellyfin.Plugin.Tally.Models;
using Jellyfin.Plugin.Tally.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tally.Tests;

public class ContinuousTsRemuxerTests
{
    private sealed class WithFfmpegAttribute : FactAttribute
    {
        public WithFfmpegAttribute()
        {
            if (ToolPath.Resolve("ffmpeg") == null)
            {
                Skip = "This playback test requires ffmpeg on PATH.";
            }
        }
    }

    private sealed class Provider : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            // The previous viewer's connection is still closing on the provider.
            return Task.FromResult(Requests == 1
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(LiveFixtures.Bytes("a-1080p60-head.ts")) });
        }
    }

    [WithFfmpeg]
    public async Task Single_connection_handoff_retries_then_publishes_playable_ts()
    {
        var provider = new Provider();
        var fetcher = new UpstreamFetcher(provider, null!, NullLogger<UpstreamFetcher>.Instance);
        var remuxer = new ContinuousTsRemuxer(fetcher, () => "ffmpeg");
        var channel = new SourceChannel { SourceId = "account", StreamUrl = "https://provider.example/live/user/pass/42.ts", XtreamSingleConnection = true };
        var segments = new List<TsInfo>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await remuxer.ReadAsync(channel, (bytes, seconds) =>
        {
            Assert.True(seconds > 0);
            segments.Add(TsSplicer.Analyze(bytes));
        }, deadline.Token);

        Assert.Equal(2, provider.Requests);
        Assert.NotNull(Assert.Single(segments).Video);
    }
}
