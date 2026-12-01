using System.Globalization;
using System.Net;
using System.Text;

namespace SpotifyNavidrome;

public sealed record ReportPlaylist(string ListName, string PlaylistId, PlaylistState? State, DestinationState? Destination);

public static class PlaylistStatusReport
{
    public const string FileName = "playlist-status.html";

    public static void Write(string directory, IEnumerable<ReportPlaylist> playlists, IReadOnlySet<string> uniqueArtistNames)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".playlist-status.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(Header);
                foreach (var playlist in playlists)
                {
                    WritePlaylist(writer, playlist, uniqueArtistNames);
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

    public static HashSet<string> UniqueArtistNames(IEnumerable<string> names) => names.Select(TrackMatcher.Normalize)
        .Where(name => name.Length > 0)
        .GroupBy(name => name, StringComparer.Ordinal)
        .Where(group => group.Count() == 1)
        .Select(group => group.Key)
        .ToHashSet(StringComparer.Ordinal);

    private static void WritePlaylist(TextWriter writer, ReportPlaylist playlist, IReadOnlySet<string> uniqueArtistNames)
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
        writer.Write($"<section><p class=\"list-name\">{Html(playlist.ListName)}</p><h2><a href=\"{url}\">{name}</a></h2>");
        writer.Write($"<p class=\"summary\"><strong>{state}</strong>");
        if (success is not null)
        {
            var found = success.Snapshot.Tracks.Count(track => success.MatchedAlbums.ContainsKey(track.Id));
            var time = success.SyncedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
            writer.Write($" · {found}/{success.Snapshot.Tracks.Length} found in Navidrome · Last successful sync {time}");
        }
        else
        {
            writer.Write(" · Waiting for a successful sync");
        }

        writer.Write($". {failure}</p>");
        if (snapshot is not null)
        {
            writer.Write("<div class=\"table\"><table aria-label=\"" + name + " tracks\">" +
                "<thead><tr><th scope=\"col\">#</th><th scope=\"col\">Track</th><th scope=\"col\">Artist</th>" +
                "<th scope=\"col\">Spotify release</th><th scope=\"col\">Navidrome release</th><th scope=\"col\">Status</th></tr></thead><tbody>");
            for (var index = 0; index < snapshot.Tracks.Length; index++)
            {
                var track = snapshot.Tracks[index];
                string? navidromeAlbum = null;
                var status = success is null ? "pending"
                    : success.MatchedAlbums.TryGetValue(track.Id, out navidromeAlbum) ? "found"
                    : uniqueArtistNames.Contains(TrackMatcher.Normalize(track.Artists[0])) ? "missing" : "unmatched";
                var label = status switch
                {
                    "found" => "Found in Navidrome",
                    "missing" => "Artist in Lidarr · Missing from Navidrome",
                    "unmatched" => "No match",
                    _ => "Pending"
                };
                writer.Write($"<tr data-status=\"{status}\"><td>{index + 1}</td><th scope=\"row\">{Html(track.Title)}</th>" +
                    $"<td>{Html(string.Join(", ", track.Artists))}</td><td>{Html(track.Album ?? "—")}</td>" +
                    $"<td>{Html(navidromeAlbum ?? "—")}</td><td>{label}</td></tr>");
            }

            writer.Write("</tbody></table></div>");
        }

        writer.WriteLine("</section>");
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
          section { margin-block: 2rem; }
          h1, h2, p { margin-block: 0 .4rem; }
          .list-name, .summary { color: GrayText; }
          .filters { display: flex; flex-wrap: wrap; gap: .75rem 1.25rem; margin-block: 1rem; }
          input, select { font: inherit; max-width: 100%; }
          .table { overflow-x: auto; }
          table { width: 100%; border-collapse: collapse; }
          th, td { padding: .5rem; text-align: left; vertical-align: top; border-bottom: 1px solid GrayText; }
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
          const rows = [...document.querySelectorAll('tr[data-status]')];
          function filterTracks() {
            const query = search.value.trim().toLocaleLowerCase();
            let visible = 0;
            for (const row of rows) {
              row.hidden = (statusFilter.value !== '' && row.dataset.status !== statusFilter.value) ||
                !row.textContent.toLocaleLowerCase().includes(query);
              if (!row.hidden) visible++;
            }
            count.textContent = `${visible} of ${rows.length} tracks shown`;
          }
          search.addEventListener('input', filterTracks);
          statusFilter.addEventListener('change', filterTracks);
          document.getElementById('filters').hidden = rows.length === 0;
          filterTracks();
        </script>
        </body>
        </html>
        """;
}
