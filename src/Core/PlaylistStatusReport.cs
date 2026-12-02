using System.Globalization;
using System.Net;
using System.Text;

namespace SpotifyNavidrome;

public sealed record ReportPlaylist(string ListName, string PlaylistId, PlaylistState? State, DestinationState? Destination,
    Uri? LidarrWebUri = null);
public sealed record LidarrCatalogTrack(string? Title, int DurationMs, LidarrCatalogRelease Release);
public sealed record LidarrCatalogRelease(int Id, string? Title, string? Disambiguation, string? AlbumTitle, string? ForeignAlbumId);

public static class PlaylistStatusReport
{
    public const string FileName = "playlist-status.html";

    public static void Write(string directory, IEnumerable<ReportPlaylist> playlists,
        IReadOnlyDictionary<string, LidarrCatalogTrack[]> catalog)
    {
        var reportPlaylists = playlists as IReadOnlyCollection<ReportPlaylist> ?? playlists.ToArray();
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".playlist-status.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(Header);
                foreach (var playlist in reportPlaylists)
                {
                    WritePlaylist(writer, playlist, catalog, reportPlaylists.Count == 1);
                }

                writer.Write(Footer);
            }

            File.Move(temporary, Path.Combine(directory, FileName), overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static Dictionary<string, T> UniqueArtists<T>(IEnumerable<T> artists, Func<T, string> artistName) =>
        artists.GroupBy(artist => TrackMatcher.Normalize(artistName(artist)), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0 && group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);

    private static void WritePlaylist(TextWriter writer, ReportPlaylist playlist,
        IReadOnlyDictionary<string, LidarrCatalogTrack[]> catalog, bool expanded)
    {
        var destination = playlist.Destination;
        var success = destination?.LastSuccessfulSync;
        var snapshot = success?.Snapshot ?? playlist.State?.Snapshot;
        var failure = destination?.RefreshFailure switch
        {
            PlaylistRefreshFailure.Spotify => "Spotify refresh failed.",
            PlaylistRefreshFailure.Navidrome => "Navidrome sync failed.",
            _ => ""
        };
        var state = success is null ? "Pending" : failure.Length > 0 ? "Stale" : "Current";
        var name = Html(snapshot?.Name ?? playlist.PlaylistId);
        var url = Html(SpotifyHtmlSource.PlaylistUrl(playlist.PlaylistId));
        writer.Write(expanded ? "<details class=\"playlist\" open>" : "<details class=\"playlist\">");
        writer.Write($"<summary><span class=\"playlist-summary\"><span class=\"playlist-name\">{name}</span>" +
            $"<span class=\"list-name\">{Html(playlist.ListName)}</span><span class=\"sync-status\"><strong>{state}</strong>");
        if (success is not null)
        {
            var found = success.Snapshot.Tracks.Count(track => success.MatchedAlbums.ContainsKey(track.Id));
            var time = success.SyncedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            writer.Write($" · {found}/{success.Snapshot.Tracks.Length} found in Navidrome · Last successful sync {time}");
        }
        else
        {
            writer.Write(" · Waiting for a successful sync");
            if (snapshot is not null)
            {
                writer.Write($" · {snapshot.Tracks.Length} tracks");
            }
        }

        writer.Write($". {failure}</span></span></summary>" +
            $"<p class=\"spotify-link\"><a href=\"{url}\" aria-label=\"Open {name} in Spotify\">Open in Spotify</a></p>");
        if (snapshot is not null)
        {
            writer.Write("<div class=\"table\"><table aria-label=\"" + name + " tracks\">" +
                "<thead><tr><th scope=\"col\">#</th><th scope=\"col\">Track</th><th scope=\"col\">Artist</th>" +
                "<th scope=\"col\">Lidarr release</th><th scope=\"col\">Status</th></tr></thead><tbody>");
            for (var index = 0; index < snapshot.Tracks.Length; index++)
            {
                var track = snapshot.Tracks[index];
                (string status, LidarrCatalogRelease[] releases) = success is null ? ("pending", [])
                    : success.MatchedAlbums.ContainsKey(track.Id) ? ("found", [])
                    : FindLidarrReleases(track, catalog);
                var label = status switch
                {
                    "found" => "Found in Navidrome",
                    "missing" => "Artist in Lidarr · Missing from Navidrome",
                    "missing-lidarr" => "Artist in Lidarr · Track missing from Lidarr",
                    "unmatched" => "No match",
                    _ => "Pending"
                };
                writer.Write($"<tr data-status=\"{status}\"><td>{index + 1}</td><th scope=\"row\">{Html(track.Title)}</th>" +
                    $"<td>{Html(string.Join(", ", track.Artists))}</td><td>");
                WriteReleases(writer, releases, playlist.LidarrWebUri);
                writer.Write($"</td><td>{label}</td></tr>");
            }

            writer.Write("</tbody></table></div>");
        }

        writer.WriteLine("</details>");
    }

    private static (string Status, LidarrCatalogRelease[] Releases) FindLidarrReleases(
        SpotifyTrack track, IReadOnlyDictionary<string, LidarrCatalogTrack[]> catalog)
    {
        if (!catalog.TryGetValue(TrackMatcher.Normalize(track.Artists[0]), out var tracks))
        {
            return ("unmatched", []);
        }

        var releases = tracks.Where(candidate => TrackMatcher.HasMatchingTitle(track.Title, candidate.Title) &&
                TrackMatcher.DurationDifferenceMs(track.DurationMs, candidate.DurationMs) is not > TrackMatcher.MaximumDurationDifferenceMs)
            .Select(candidate => candidate.Release)
            .DistinctBy(release => release.Id)
            .OrderBy(release => release.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(release => release.AlbumTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(release => release.Id)
            .ToArray();
        return (releases.Length > 0 ? "missing" : "missing-lidarr", releases);
    }

    private static void WriteReleases(TextWriter writer, LidarrCatalogRelease[] releases, Uri? lidarrWebUri)
    {
        if (releases.Length == 0)
        {
            writer.Write("—");
            return;
        }

        writer.Write("<ul class=\"lidarr-releases\">");
        foreach (var release in releases)
        {
            var title = string.IsNullOrWhiteSpace(release.Title) ? release.AlbumTitle : release.Title;
            var label = string.IsNullOrWhiteSpace(title) ? "Unnamed release" : title;
            if (!string.IsNullOrWhiteSpace(release.Disambiguation))
            {
                label += $" ({release.Disambiguation})";
            }

            if (!string.IsNullOrWhiteSpace(release.AlbumTitle) &&
                !string.Equals(title, release.AlbumTitle, StringComparison.OrdinalIgnoreCase))
            {
                label += $" · {release.AlbumTitle}";
            }

            writer.Write("<li>");
            if (lidarrWebUri is not null && Guid.TryParse(release.ForeignAlbumId, out var albumId) && albumId != Guid.Empty)
            {
                var href = new Uri(lidarrWebUri, $"album/{albumId:D}");
                writer.Write($"<a href=\"{Html(href.AbsoluteUri)}\">{Html(label)}</a>");
            }
            else
            {
                writer.Write(Html(label));
            }

            writer.Write("</li>");
        }

        writer.Write("</ul>");
    }

    private static string Html(string value) => WebUtility.HtmlEncode(value);

    private const string Header = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Spotify playlist status</title>
        <style>
          :root { color-scheme: light dark; font: 16px/1.5 system-ui, sans-serif; }
          body { max-width: 76rem; margin: auto; padding: 1.5rem; }
          h1 { margin-block: 0 .4rem; }
          .playlist { border-bottom: 1px solid GrayText; }
          summary { cursor: pointer; padding-block: .75rem; }
          .playlist-summary { display: inline-block; max-width: calc(100% - 1.5rem); vertical-align: top; overflow-wrap: anywhere; }
          .playlist-summary > span { display: block; }
          .playlist-name { font-size: 1.25rem; font-weight: bold; }
          .list-name, .sync-status { color: GrayText; }
          .spotify-link { margin-block: 0 .5rem; }
          .filters { display: flex; flex-wrap: wrap; gap: .75rem 1.25rem; margin-block: 1rem; }
          input, select { font: inherit; max-width: 100%; }
          .table { overflow-x: auto; }
          table { width: 100%; border-collapse: collapse; }
          th, td { padding: .5rem; text-align: left; vertical-align: top; border-bottom: 1px solid GrayText; }
          .lidarr-releases { list-style: none; margin: 0; padding: 0; }
          [hidden] { display: none; }
        </style>
        </head>
        <body>
        <main>
        <h1>Spotify playlist status</h1>
        <div id="filters" class="filters" hidden>
          <label>Search tracks <input id="search" type="search"></label>
          <label>Status <select id="status">
            <option value="">All statuses</option>
            <option value="found">Found in Navidrome</option>
            <option value="missing">Artist in Lidarr · Missing from Navidrome</option>
            <option value="missing-lidarr">Artist in Lidarr · Track missing from Lidarr</option>
            <option value="unmatched">No match</option>
            <option value="pending">Pending</option>
          </select></label>
          <output id="count" aria-live="polite"></output>
        </div>
        """;

    private const string Footer = """
        </main>
        <script>
          const search = document.getElementById('search');
          const statusFilter = document.getElementById('status');
          const count = document.getElementById('count');
          const playlists = [...document.querySelectorAll('details.playlist')].map(element => ({
            element,
            rows: [...element.querySelectorAll('tr[data-status]')],
            wasOpen: element.open
          }));
          const total = playlists.reduce((sum, playlist) => sum + playlist.rows.length, 0);
          let wasFiltering = false;
          function filterTracks() {
            const query = search.value.trim().toLocaleLowerCase();
            const status = statusFilter.value;
            const filtering = query !== '' || status !== '';
            let matches = 0;
            for (const playlist of playlists) {
              if (filtering && !wasFiltering) playlist.wasOpen = playlist.element.open;

              let playlistMatches = 0;
              for (const row of playlist.rows) {
                row.hidden = (status !== '' && row.dataset.status !== status) ||
                  (query !== '' && !row.textContent.toLocaleLowerCase().includes(query));
                if (!row.hidden) playlistMatches++;
              }

              playlist.element.hidden = filtering && playlistMatches === 0;
              if (filtering) {
                playlist.element.open = playlistMatches > 0;
              } else if (wasFiltering) {
                playlist.element.open = playlist.wasOpen;
              }
              matches += playlistMatches;
            }
            count.textContent = filtering ? `${matches} of ${total} tracks match` : `${total} ${total === 1 ? 'track' : 'tracks'}`;
            wasFiltering = filtering;
          }
          search.addEventListener('input', filterTracks);
          statusFilter.addEventListener('change', filterTracks);
          document.getElementById('filters').hidden = total === 0;
          filterTracks();
        </script>
        </body>
        </html>
        """;
}
