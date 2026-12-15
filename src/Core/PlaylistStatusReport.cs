using System.Globalization;
using System.Net;
using System.Text;

namespace SpotifyNavidrome;

public sealed record ReportPlaylist(string ListName, string PlaylistId, PlaylistState? State, DestinationState? Destination,
    Uri? LidarrWebUri = null, string? CommandFailure = null);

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
            writer.Write($" · {found}/{success.Snapshot.Tracks.Length} found in Navidrome · Last successful Navidrome sync {time}");
        }
        else
        {
            writer.Write(" · Waiting for a successful sync");
            if (snapshot is not null)
            {
                writer.Write($" · {snapshot.Tracks.Length} tracks");
            }
        }

        if (snapshot?.TrackLimit is { } trackLimit)
        {
            writer.Write($" · {Html(trackLimit.Describe())}");
        }

        var imports = playlist.State?.Imports;
        var failed = imports?.Values.SelectMany(items => items).Where(item => ImportLookup.IsFailure(item.Status))
            .Distinct().Count() ?? 0;
        writer.Write($". {failure}</span>");
        if (imports?.Count > 0) writer.Write($"<span>Lidarr import · {failed} unresolved lookups</span>");
        if (playlist.CommandFailure is { } error) writer.Write($"<strong>{Html(error)} Check Lidarr logs.</strong>");
        writer.Write("</span></summary>" +
            $"<p class=\"spotify-link\"><a href=\"{url}\" aria-label=\"Open {name} in Spotify\">Open in Spotify</a></p>");
        if (snapshot is not null)
        {
            writer.Write("<div class=\"table\"><table aria-label=\"" + name + " tracks\">" +
                "<thead><tr><th scope=\"col\">#</th><th scope=\"col\">Track</th><th scope=\"col\">Artist</th>" +
                "<th scope=\"col\">Lidarr album</th><th scope=\"col\">Status</th><th scope=\"col\">Lidarr import</th></tr></thead><tbody>");
            // Keep the last successful Navidrome rows, but expose lookups for newly requested tracks too.
            var rows = snapshot.Tracks;
            if (destination?.RefreshFailure == PlaylistRefreshFailure.Navidrome && success is not null &&
                playlist.State?.Snapshot is { } latest)
            {
                var previous = rows.Select(track => track.Id).ToHashSet(StringComparer.Ordinal);
                rows = [.. rows, .. latest.Tracks.Where(track => !previous.Contains(track.Id))];
            }
            for (var index = 0; index < rows.Length; index++)
            {
                var track = rows[index];
                var pending = success is null || index >= snapshot.Tracks.Length;
                (string status, LidarrAlbumMatch[] albums) = pending ? ("pending", [])
                    : success!.MatchedAlbums.ContainsKey(track.Id) ? ("found", [])
                    : FindLidarrAlbums(track, catalog);
                var label = status switch
                {
                    "found" => "Found in Navidrome",
                    "lidarr-file" => "File in Lidarr · No Navidrome match",
                    "missing" => "Cataloged in Lidarr · No file imported · No Navidrome match",
                    "missing-lidarr" => "Artist in Lidarr · Track missing from Lidarr",
                    "unmatched" => "No match",
                    _ => "Pending"
                };
                var position = index < snapshot.Tracks.Length ? (index + 1).ToString(CultureInfo.InvariantCulture) : "New";
                writer.Write($"<tr data-status=\"{status}\"><td>{position}</td><th scope=\"row\">{Html(track.Title)}</th>" +
                    $"<td>{Html(string.Join(", ", track.Artists))}</td><td>");
                WriteAlbums(writer, albums, playlist.LidarrWebUri);
                writer.Write($"</td><td>{label}</td>");
                WriteImports(writer, imports?.GetValueOrDefault(track.Id));
                writer.Write("</tr>");
            }

            writer.Write("</tbody></table></div>");
        }

        writer.WriteLine("</details>");
    }

    private static void WriteImports(TextWriter writer, ImportLookup[]? items)
    {
        if (items is not { Length: > 0 }) items = [new("", null, LookupStatus.Pending)];
        var keys = string.Join(" ", items.Select(item => item.Status));
        writer.Write($"<td data-import=\"{keys}\">");
        foreach (var item in items)
        {
            var label = item.Status switch
            {
                LookupStatus.Existing => "Already in Lidarr",
                LookupStatus.Resolved => "Resolved",
                LookupStatus.AlbumUnknown => "Album unknown",
                LookupStatus.AlbumNotFound => "Album not found",
                LookupStatus.ArtistNotFound => "Artist not found",
                LookupStatus.Failed => "Lookup failed",
                _ => "Pending"
            };
            writer.Write("<div>");
            if (items.Length > 1) writer.Write($"{Html(item.Artist)} · ");
            writer.Write(label);
            if (ImportLookup.IsFailure(item.Status) && item.Album is not null) writer.Write($" · {Html(item.Album)}");
            writer.Write("</div>");
        }
        writer.Write("</td>");
    }

    private static (string Status, LidarrAlbumMatch[] Albums) FindLidarrAlbums(
        SpotifyTrack track, IReadOnlyDictionary<string, LidarrCatalogTrack[]> catalog)
    {
        if (!catalog.TryGetValue(TrackMatcher.Normalize(track.Artists[0]), out var tracks))
        {
            return ("unmatched", []);
        }

        var alternateRecording = LidarrCatalog.FindRecordingForTitle(track, tracks);
        var albums = LidarrCatalog.MatchAlbums(track, tracks, alternateRecording);
        return (albums.Length == 0 ? "missing-lidarr" : albums[0].HasFile ? "lidarr-file" : "missing", albums);
    }

    private static void WriteAlbums(TextWriter writer, LidarrAlbumMatch[] albums, Uri? lidarrWebUri)
    {
        if (albums.Length == 0)
        {
            writer.Write("—");
            return;
        }

        writer.Write("<ul class=\"lidarr-albums\">");
        WriteAlbum(writer, albums[0], lidarrWebUri);
        writer.Write("</ul>");
        if (albums.Length == 1)
        {
            return;
        }

        writer.Write($"<details class=\"more-albums\"><summary><span class=\"show-more\">Show more ({albums.Length - 1})</span>" +
            "<span class=\"show-less\">Show less</span></summary><ul class=\"lidarr-albums\">");
        foreach (var album in albums.AsSpan(1))
        {
            WriteAlbum(writer, album, lidarrWebUri);
        }

        writer.Write("</ul></details>");
    }

    private static void WriteAlbum(TextWriter writer, LidarrAlbumMatch match, Uri? lidarrWebUri)
    {
        var album = match.Album;
        var title = Html(string.IsNullOrWhiteSpace(album.Title) ? "Unnamed album" : album.Title);
        writer.Write("<li>");
        if (lidarrWebUri is not null && album.ForeignAlbumId is { } albumId)
        {
            var href = new Uri(lidarrWebUri, $"album/{albumId:D}");
            writer.Write($"<a href=\"{Html(href.AbsoluteUri)}\">{title}</a>");
        }
        else
        {
            writer.Write(title);
        }

        if (match.HasFile)
        {
            writer.Write(" <span class=\"lidarr-file\">· File in Lidarr</span>");
        }

        writer.Write("</li>");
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
          .lidarr-albums { list-style: none; margin: 0; padding: 0; }
          .more-albums summary { padding-block: 0; }
          .more-albums:not([open]) .show-less, .more-albums[open] .show-more { display: none; }
          [hidden] { display: none; }
        </style>
        </head>
        <body>
        <main>
        <h1>Spotify playlist status</h1>
        <p>Current and Stale describe the Navidrome sync. Resolved means metadata was submitted to Lidarr.
          Check the library to confirm an addition.</p>
        <div id="filters" class="filters" hidden>
          <label>Search tracks <input id="search" type="search"></label>
          <label>Status <select id="status">
            <option value="">All statuses</option>
            <option value="found">Found in Navidrome</option>
            <option value="lidarr-file">File in Lidarr · No Navidrome match</option>
            <option value="missing">Cataloged in Lidarr · No file imported · No Navidrome match</option>
            <option value="missing-lidarr">Artist in Lidarr · Track missing from Lidarr</option>
            <option value="unmatched">No match</option>
            <option value="pending">Pending</option>
          </select></label>
          <label>Lidarr import <select id="import-status">
            <option value="">All lookups</option>
            <option value="Existing">Already in Lidarr</option>
            <option value="Resolved">Resolved</option>
            <option value="AlbumUnknown">Album unknown</option>
            <option value="AlbumNotFound">Album not found</option>
            <option value="ArtistNotFound">Artist not found</option>
            <option value="Failed">Lookup failed</option>
            <option value="Pending">Pending</option>
          </select></label>
          <output id="count" aria-live="polite"></output>
        </div>
        """;

    private const string Footer = """
        </main>
        <script>
          const search = document.getElementById('search');
          const statusFilter = document.getElementById('status');
          const importFilter = document.getElementById('import-status');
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
            const lookup = importFilter.value;
            const filtering = query !== '' || status !== '' || lookup !== '';
            let matches = 0;
            for (const playlist of playlists) {
              if (filtering && !wasFiltering) playlist.wasOpen = playlist.element.open;

              let playlistMatches = 0;
              for (const row of playlist.rows) {
                row.hidden = (status !== '' && row.dataset.status !== status) ||
                  (lookup !== '' && !row.lastElementChild.dataset.import.split(' ').includes(lookup)) ||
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
          importFilter.addEventListener('change', filterTracks);
          document.getElementById('filters').hidden = total === 0;
          filterTracks();
        </script>
        </body>
        </html>
        """;
}
