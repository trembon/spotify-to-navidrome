using System.Data.Common;
using NLog;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;

namespace SpotifyNavidrome.Lidarr;

public sealed class SpotifyPlaylistReport(IImportListFactory lists, IAppFolderInfo folders, IArtistService artists,
    IMainDatabase database, Logger logger)
    : IHandle<CommandExecutedEvent>
{
    private static readonly object WriteLock = new();

    public void Handle(CommandExecutedEvent message)
    {
        var command = message.Command;
        if (command.Body is not ImportListSyncCommand sync) return;

        lock (WriteLock)
        {
            try
            {
                // Scheduled batches can run with no lists due. Only update lists fetched by this command.
                foreach (var list in lists.All().Where(list => list.Settings is SpotifyNavidromeImportListSettings
                    && (sync.DefinitionId is null || list.Id == sync.DefinitionId)))
                {
                    lock (SpotifyNavidromeImportList.ListLock(list.Id))
                    {
                        var store = SpotifyNavidromeImportList.OpenStore(folders, list.Id);
                        var state = store.Read();
                        if (sync.DefinitionId is null && !(state.LastFetchedUtc >= command.StartedAt)) continue;
                        var failure = command.Status == CommandStatus.Completed && command.Result != CommandResult.Unsuccessful
                            ? null : sync.DefinitionId is null ? "Shared Lidarr import batch failed." : "Lidarr list import failed.";
                        if (failure == state.CommandFailure) continue;
                        state.CommandFailure = failure;
                        store.Write(state);
                    }
                }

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

        var catalog = new LidarrPlaylistCatalog(artists, database);
        foreach (var (directory, group) in groups)
        {
            try
            {
                var playlists = group.OrderBy(list => list.Id).SelectMany(ReadPlaylists).ToArray();
                var unmatched = playlists.Select(playlist => playlist.Destination?.LastSuccessfulSync)
                    .OfType<PlaylistSyncResult>()
                    .SelectMany(sync => sync.Snapshot.Tracks.Where(track => !sync.MatchedAlbums.ContainsKey(track.Id)));
                PlaylistStatusReport.Write(directory, playlists, catalog.Read(unmatched));
            }
            catch (Exception ex) when (PlaylistRefresh.IsSourceFailure(ex) || ex is DbException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                logger.Warn(ex, "Could not write Spotify playlist report to {0}.", directory);
            }
        }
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
            yield return new ReportPlaylist(list.Name, id, playlist, destination, lidarrWebUri, state.CommandFailure);
        }
    }
}
