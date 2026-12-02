using System.Data.Common;
using NLog;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;

namespace SpotifyNavidrome.Lidarr;

public sealed class SpotifyPlaylistReport(IImportListFactory lists, IAppFolderInfo folders, IArtistService artists,
    IMainDatabase database, Logger logger)
    : IHandle<ImportListSyncCompleteEvent>
{
    private static readonly object WriteLock = new();

    public void Handle(ImportListSyncCompleteEvent message)
    {
        lock (WriteLock)
        {
            try
            {
                WriteReports();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Could not prepare Spotify playlist reports.");
            }
        }
    }

    private void WriteReports()
    {
        var groups = new Dictionary<string, List<ImportListDefinition>>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var list in lists.All())
        {
            if (list.Settings is not SpotifyNavidromeImportListSettings settings ||
                string.IsNullOrWhiteSpace(settings.ReportOutputFolder))
            {
                continue;
            }

            var path = settings.ReportOutputFolder.Trim();
            try
            {
                if (!Path.IsPathFullyQualified(path))
                {
                    throw new ArgumentException("Report Output Folder must be an absolute path.");
                }

                var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!groups.TryGetValue(directory, out var group))
                {
                    group = [];
                    groups.Add(directory, group);
                }

                group.Add(list);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                logger.Warn(ex, "Invalid Spotify Report Output Folder for import list {0}.", list.Id);
            }
        }

        if (groups.Count == 0)
        {
            return;
        }

        var uniqueArtists = PlaylistStatusReport.UniqueArtists(artists.GetAllArtists(), artist => artist.Name);
        foreach (var (directory, group) in groups)
        {
            try
            {
                var playlists = group.OrderBy(list => list.Id).SelectMany(ReadPlaylists).ToArray();
                PlaylistStatusReport.Write(directory, playlists, ReadCatalog(playlists, uniqueArtists));
            }
            catch (Exception ex) when (PlaylistRefresh.IsSourceFailure(ex) || ex is DbException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                logger.Warn(ex, "Could not write Spotify playlist report to {0}.", directory);
            }
        }
    }

    private Dictionary<string, LidarrCatalogTrack[]> ReadCatalog(ReportPlaylist[] playlists,
        IReadOnlyDictionary<string, Artist> uniqueArtists)
    {
        var artistNames = playlists.Select(playlist => playlist.Destination?.LastSuccessfulSync)
            .OfType<PlaylistSyncResult>()
            .SelectMany(sync => sync.Snapshot.Tracks.Where(track => !sync.MatchedAlbums.ContainsKey(track.Id)))
            .Select(track => TrackMatcher.Normalize(track.Artists[0]))
            .Distinct(StringComparer.Ordinal)
            .Where(uniqueArtists.ContainsKey)
            .ToArray();
        var artistIds = artistNames.Select(name => uniqueArtists[name].ArtistMetadataId).Distinct();

        // Lidarr's artist-track service filters by selected release. A catalog entry can be on any stored release.
        var tracks = artistIds.Chunk(500).SelectMany(batch => database.QueryJoined<Track, AlbumRelease, Album>(
                new SqlBuilder(database.DatabaseType)
                    .Join<Track, AlbumRelease>((track, release) => track.AlbumReleaseId == release.Id)
                    .Join<AlbumRelease, Album>((release, album) => release.AlbumId == album.Id)
                    .Where<Track>(track => batch.Contains(track.ArtistMetadataId)),
                (track, release, album) =>
                {
                    track.AlbumRelease = release;
                    track.Album = album;
                    return track;
                }))
            .ToLookup(track => track.ArtistMetadataId, track =>
            {
                var release = track.AlbumRelease.Value;
                var album = track.Album;
                return new LidarrCatalogTrack(track.Title, track.Duration,
                    new LidarrCatalogRelease(release.Id, release.Title, release.Disambiguation, album.Title, album.ForeignAlbumId));
            });

        return artistNames.ToDictionary(name => name, name => tracks[uniqueArtists[name].ArtistMetadataId].ToArray(),
            StringComparer.Ordinal);
    }

    private IEnumerable<ReportPlaylist> ReadPlaylists(ImportListDefinition list)
    {
        var settings = (SpotifyNavidromeImportListSettings)list.Settings;
        var uri = SubsonicClient.ServerUri(settings.NavidromeUrl);
        var destinationKey = uri is not null && !string.IsNullOrWhiteSpace(settings.Username)
            ? SnapshotStore.DestinationKey(uri, settings.Username.Trim()) : null;
        var lidarrWebUri = settings.LidarrWebUri;
        var state = SpotifyNavidromeImportList.OpenStore(folders, list.Id).Read();
        foreach (var id in settings.PlaylistIds)
        {
            var playlist = state.Playlists.GetValueOrDefault(id);
            var destination = destinationKey is null ? null : playlist?.Destinations.GetValueOrDefault(destinationKey);
            yield return new ReportPlaylist(list.Name, id, playlist, destination, lidarrWebUri);
        }
    }
}
