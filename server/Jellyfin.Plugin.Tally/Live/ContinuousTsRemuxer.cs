using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Jellyfin.Plugin.Tally.Models;
using Jellyfin.Plugin.Tally.Services;

namespace Jellyfin.Plugin.Tally.Live;

/// <summary>Feeds a single provider connection to Jellyfin's ffmpeg and publishes completed MPEG-TS
/// segments to the same HLS window used by viewers and recordings. The codecs are copied.</summary>
internal sealed class ContinuousTsRemuxer(UpstreamFetcher fetcher, Func<string?> encoderPath)
{
    private static readonly TimeSpan SegmentTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _singleConnectionSources = new();

    internal async Task ReadAsync(SourceChannel channel, Action<byte[], double> publish, CancellationToken ct)
    {
        var slot = channel.XtreamSingleConnection ? _singleConnectionSources.GetOrAdd(channel.SourceId, _ => new SemaphoreSlim(1)) : null;
        if (slot != null)
        {
            await slot.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await ReadSegmentsAsync(channel, publish, ct).ConfigureAwait(false);
        }
        finally
        {
            slot?.Release();
        }
    }

    private async Task ReadSegmentsAsync(SourceChannel channel, Action<byte[], double> publish, CancellationToken ct)
    {
        var ffmpeg = ToolPath.Resolve(encoderPath()) ?? throw new FileNotFoundException("Jellyfin ffmpeg is unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SegmentTimeout);
        using var response = await OpenAsync(channel, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var dir = Directory.CreateTempSubdirectory("tally-ts-");
        try
        {
            var start = new ProcessStartInfo(ffmpeg)
            {
                WorkingDirectory = dir.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // ffmpeg reports filename,start,end on stdout only after closing each segment.
            // Pass the media on stdin so the provider URL never appears on the command line.
            foreach (var arg in new[] { "-nostdin", "-loglevel", "quiet", "-f", "mpegts", "-i", "pipe:0",
                "-map", "0:v:0?", "-map", "0:a?", "-c", "copy", "-f", "segment", "-segment_time", "3",
                "-segment_list_type", "csv", "-segment_list", "pipe:1", "%d.ts" })
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start) ?? throw new IOException("Could not start ffmpeg.");
            var pumping = PumpAsync(input, process.StandardInput.BaseStream, timeout.Token);
            try
            {
                var index = 0;
                while (await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                {
                    var fields = line.Split(',');
                    var fileName = index.ToString(CultureInfo.InvariantCulture) + ".ts";
                    if (fields.Length != 3 || fields[0] != fileName ||
                        !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var from) ||
                        !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var to) ||
                        !double.IsFinite(to - from) || to <= from)
                    {
                        throw new InvalidDataException("Invalid ffmpeg segment.");
                    }

                    var path = Path.Combine(dir.FullName, fileName);
                    if (new FileInfo(path).Length > UpstreamFetcher.MaxBufferedBytes)
                    {
                        throw new InvalidDataException("Transport stream segment too large.");
                    }

                    var bytes = await File.ReadAllBytesAsync(path, timeout.Token).ConfigureAwait(false);
                    File.Delete(path);
                    publish(bytes, to - from);
                    timeout.CancelAfter(SegmentTimeout);
                    index++;
                }

                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    throw new InvalidDataException("ffmpeg could not segment the transport stream.");
                }
            }
            finally
            {
                timeout.Cancel();
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync().ConfigureAwait(false);
                await pumping.ConfigureAwait(false);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private async Task<HttpResponseMessage> OpenAsync(SourceChannel channel, CancellationToken ct)
    {
        var uri = new Uri(channel.StreamUrl);
        for (var attempt = 0; ; attempt++)
        {
            var response = await fetcher.OpenContinuousStreamAsync(uri, channel.Headers, ct).ConfigureAwait(false)
                ?? throw new HttpRequestException("Provider did not answer.");
            // Some servers release the previous subscription slot only after their next write
            // detects the closed socket. Give that handoff a few seconds to finish.
            if (!channel.XtreamSingleConnection || (int)response.StatusCode is not (403 or 409 or 429 or 503 or 509) || attempt >= 4)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), ct).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(Stream input, Stream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            await input.CopyToAsync(pipe, ct).ConfigureAwait(false);
        }
    }
}
