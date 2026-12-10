using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Tally.Models;

namespace Jellyfin.Plugin.Tally.Sources;

public class SourceSnapshot
{
    public string SourceName { get; set; } = string.Empty;

    public IReadOnlyList<SourceChannel> Channels { get; set; } = new List<SourceChannel>();

    /// <summary>Programmes keyed by tvg-id (as declared by the EPG).</summary>
    public IReadOnlyDictionary<string, List<Programme>> ProgrammesByTvgId { get; set; }
        = new Dictionary<string, List<Programme>>();

    public string? Error { get; set; }

    /// <summary>A definitive response invalidates cached playback URLs, even when the refresh failed.</summary>
    public bool DiscardPreviousChannels { get; set; }

    /// <summary>Web page sources: pages the crawl (or search pass) read.</summary>
    public int PagesVisited { get; set; }
}

/// <summary>A pluggable provider of live channels + optional EPG data.</summary>
public interface ISourceAdapter
{
    SourceDefinition Definition { get; }

    Task<SourceSnapshot> RefreshAsync(CancellationToken cancellationToken);
}
