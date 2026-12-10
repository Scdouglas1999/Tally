using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.Tally.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Tally.Sources;

/// <summary>Reads an Xtream account's live channels directly from its player API.</summary>
public sealed class XtreamSourceAdapter(SourceDefinition definition, IHttpClientFactory httpClientFactory, ILogger logger) : ISourceAdapter
{
    public SourceDefinition Definition { get; } = definition;

    public async Task<SourceSnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        var snapshot = new SourceSnapshot { SourceName = Definition.Name };
        if (!Uri.TryCreate(Definition.XtreamServerUrl?.Trim(), UriKind.Absolute, out var server)
            || server.Scheme is not ("http" or "https") || server.Host.Length == 0
            || server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0)
        {
            snapshot.DiscardPreviousChannels = true;
            snapshot.Error = "Enter the Xtream server's HTTP or HTTPS base URL.";
            return snapshot;
        }

        var username = Definition.XtreamUsername;
        var password = Definition.XtreamPassword;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)
            || username is "." or ".." || password is "." or "..")
        {
            snapshot.DiscardPreviousChannels = true;
            snapshot.Error = "Enter a valid Xtream username and password.";
            return snapshot;
        }

        var root = server.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (root.EndsWith("/player_api.php", StringComparison.OrdinalIgnoreCase))
        {
            root = root[..^"/player_api.php".Length];
        }

        var user = Uri.EscapeDataString(username);
        var pass = Uri.EscapeDataString(password);
        var query = $"?username={user}&password={pass}";
        var api = root + "/player_api.php" + query;
        using var client = httpClientFactory.CreateClient("jellytv");
        var headers = Definition.Headers.ToDictionary();
        foreach (var header in headers)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (!client.DefaultRequestHeaders.Contains("User-Agent"))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Plugin.Instance?.Configuration.UserAgent ?? "JellyTV");
        }

        try
        {
            using var account = await ReadJsonAsync(client, api, cancellationToken).ConfigureAwait(false);
            var info = account.RootElement;
            if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("user_info", out var userInfo)
                || userInfo.ValueKind != JsonValueKind.Object)
            {
                snapshot.Error = "The Xtream server returned an invalid account response.";
                return snapshot;
            }

            if (AccountRejected(userInfo))
            {
                return Rejected(snapshot);
            }

            if (Field(userInfo, "auth").Length == 0 && Field(userInfo, "status").Length == 0)
            {
                snapshot.Error = "The Xtream server returned an invalid account response.";
                return snapshot;
            }

            var format = OutputFormat(userInfo, Definition.XtreamOutputFormat);
            if (format == null)
            {
                snapshot.DiscardPreviousChannels = true;
                snapshot.Error = "The Xtream account does not allow HLS or MPEG-TS live streams.";
                return snapshot;
            }

            using var streams = await ReadJsonAsync(client, api + "&action=get_live_streams", cancellationToken).ConfigureAwait(false);
            if (streams.RootElement.ValueKind != JsonValueKind.Array)
            {
                if (streams.RootElement.ValueKind == JsonValueKind.Object
                    && streams.RootElement.TryGetProperty("user_info", out var accountError) && AccountRejected(accountError))
                {
                    return Rejected(snapshot);
                }

                snapshot.Error = "The Xtream server returned an invalid live channel list.";
                return snapshot;
            }

            var categories = await ReadCategoriesAsync(client, api, cancellationToken).ConfigureAwait(false);
            var streamPath = $"{root}/live/{user}/{pass}/";
            snapshot.Channels = ReadChannels(streams.RootElement, categories, streamPath, format, headers, Field(userInfo, "max_connections") == "1");
            if (snapshot.Channels.Count == 0)
            {
                // An authenticated empty lineup withdraws all prior channels. Malformed rows can be a temporary fault.
                snapshot.DiscardPreviousChannels = streams.RootElement.GetArrayLength() == 0;
                if (!snapshot.DiscardPreviousChannels)
                {
                    snapshot.Error = "The Xtream channel list contained no usable live channel entries.";
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return Rejected(snapshot);
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            // Provider responses, request URIs and exception messages may all contain the account password.
            snapshot.Error = "Could not read the Xtream live channels. Check the server URL and credentials.";
            return snapshot;
        }

        if (snapshot.Channels.Any(channel => channel.TvgId.Length > 0))
        {
            var guide = string.IsNullOrWhiteSpace(Definition.EpgUrl) ? root + "/xmltv.php" + query : Definition.EpgUrl;
            await ReadGuideAsync(snapshot, client, guide, cancellationToken).ConfigureAwait(false);
        }

        return snapshot;
    }

    private static bool AccountRejected(JsonElement info)
    {
        var auth = Field(info, "auth");
        var status = Field(info, "status");
        return (auth.Length != 0 && auth is not ("1" or "true"))
            || (status.Length != 0 && !status.Equals("Active", StringComparison.OrdinalIgnoreCase)
                && !status.Equals("Trial", StringComparison.OrdinalIgnoreCase));
    }

    private static SourceSnapshot Rejected(SourceSnapshot snapshot)
    {
        snapshot.DiscardPreviousChannels = true;
        snapshot.Error = "The Xtream account was rejected. Check the credentials and subscription status.";
        return snapshot;
    }

    private static string? OutputFormat(JsonElement userInfo, string? preference)
    {
        var preferTs = string.Equals(preference?.Trim(), "ts", StringComparison.OrdinalIgnoreCase);
        if (!userInfo.TryGetProperty("allowed_output_formats", out var formats) || formats.ValueKind != JsonValueKind.Array)
        {
            return preferTs ? "ts" : "m3u8";
        }

        var allowed = formats.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String)
            .Select(f => f.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasTs = allowed.Contains("ts") || allowed.Contains("mpegts");
        var hasHls = allowed.Contains("m3u8") || allowed.Contains("hls");
        if (hasTs && (preferTs || !hasHls))
        {
            return "ts";
        }

        return hasHls ? "m3u8" : null;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var data = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(data, cancellationToken: deadline.Token).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, string>> ReadCategoriesAsync(HttpClient client, string api, CancellationToken ct)
    {
        var names = new Dictionary<string, string>();
        try
        {
            using var categories = await ReadJsonAsync(client, api + "&action=get_live_categories", ct).ConfigureAwait(false);
            if (categories.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in categories.RootElement.EnumerateArray())
                {
                    var id = Field(entry, "category_id");
                    var name = Field(entry, "category_name");
                    if (id.Length > 0 && name.Length > 0)
                    {
                        names[id] = name;
                    }
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsProviderFailure(ex))
        {
            logger.LogWarning("JellyTV: Xtream categories unavailable for {Source}; using the Live group", Definition.Name);
        }

        return names;
    }

    private List<SourceChannel> ReadChannels(JsonElement streams, Dictionary<string, string> categories, string streamPath,
        string format, Dictionary<string, string> headers, bool singleConnection)
    {
        var channels = new List<SourceChannel>();
        var seen = new HashSet<string>();
        var sourceId = Definition.Id.ToString("N");
        foreach (var stream in streams.EnumerateArray())
        {
            var id = Field(stream, "stream_id");
            var name = Field(stream, "name");
            if (id.Length == 0 || !id.All(char.IsAsciiDigit) || name.Length == 0 || !seen.Add(id))
            {
                continue;
            }

            var group = categories.GetValueOrDefault(Field(stream, "category_id"), "Live");
            var key = ChannelGrouper.KeyFor(name);
            channels.Add(new SourceChannel
            {
                Id = SourceChannel.MakeId(sourceId, id),
                SourceId = sourceId,
                SourceName = Definition.Name,
                SourceKind = SourceKind.Xtream,
                XtreamSingleConnection = singleConnection,
                Name = name,
                Group = group,
                GroupKey = key.Length > 0 ? "name:" + key : string.Empty,
                TvgId = Field(stream, "epg_channel_id"),
                LogoUrl = PublicIcon(Field(stream, "stream_icon")),
                Language = StreamLanguage.FromText(name) ?? StreamLanguage.FromGroup(group) ?? StreamLanguage.English,
                StreamUrl = streamPath + id + "." + format,
                Headers = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
            });
        }

        return channels;
    }

    private async Task ReadGuideAsync(SourceSnapshot snapshot, HttpClient client, string guide, CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(client.Timeout);
            using var response = await client.GetAsync(guide, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            // The shared XMLTV reader is synchronous; closing the response interrupts a stalled guide download.
            using var abort = deadline.Token.Register(response.Dispose);
            var gzipped = response.Content.Headers.ContentEncoding.Contains("gzip")
                || (response.RequestMessage?.RequestUri?.AbsolutePath ?? guide).EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
            using var gzip = gzipped ? new GZipStream(stream, CompressionMode.Decompress) : null;
            var parsed = XmlTvParser.Parse(gzip ?? stream);
            foreach (var channel in snapshot.Channels)
            {
                if (channel.LogoUrl.Length == 0 && parsed.ChannelIcons.TryGetValue(channel.TvgId, out var icon))
                {
                    channel.LogoUrl = PublicIcon(icon);
                }
            }

            foreach (var programmes in parsed.Programmes.Values)
            {
                foreach (var programme in programmes)
                {
                    if (programme.IconUrl != null && PublicIcon(programme.IconUrl).Length == 0)
                    {
                        programme.IconUrl = null;
                    }
                }
            }

            snapshot.ProgrammesByTvgId = parsed.Programmes;
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("JellyTV: Xtream guide unavailable for {Source}", Definition.Name);
        }
    }

    // These URLs are displayed directly to viewers. Some providers put the login in an image URL.
    private string PublicIcon(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var icon) || icon.Scheme is not ("http" or "https") || icon.UserInfo.Length > 0)
        {
            return string.Empty;
        }

        var password = Definition.XtreamPassword;
        return Uri.UnescapeDataString(url).Contains(password, StringComparison.Ordinal)
            || WebUtility.UrlDecode(icon.Query).Contains(password, StringComparison.Ordinal) ? string.Empty : url;
    }

    private static string Field(JsonElement entry, string key)
    {
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty(key, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty
        };
    }

    private static bool IsProviderFailure(Exception ex)
        => ex is HttpRequestException or IOException or JsonException or InvalidOperationException or ArgumentException or OperationCanceledException;
}
