using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SpotifyNavidrome;

public enum MonitorMode { None, SpecificAlbum, EntireArtist }

public sealed record ImportEntry(string Artist, string? Album = null, string? ArtistId = null, string? AlbumId = null);
public sealed record PlaylistHealth(string Name, int? Available, int? Total, bool SpotifyFailed, bool NavidromeFailed,
    int UnresolvedAlbums, int LookupFailures = 0);
public enum PlaylistRefreshFailure { Spotify, Navidrome }
public sealed record PlaylistSyncResult(PlaylistSnapshot Snapshot, DateTimeOffset SyncedAt, Dictionary<string, string?> MatchedAlbums);

public sealed class ImportListState
{
    public DateTime? LastFetchedUtc { get; set; }
    public string? CommandFailure { get; set; }
    public Dictionary<string, PlaylistState> Playlists { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Albums { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, SpotifyAlbumPosition> AlbumPositions { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, CachedMusicBrainzRelease> MusicBrainzReleases { get; init; } = new(StringComparer.Ordinal);
}

public sealed class PlaylistState
{
    public Dictionary<string, ImportLookup[]> Imports { get; set; } = new(StringComparer.Ordinal);
    public PlaylistSnapshot? Snapshot { get; set; }
    public PlaylistHealth? Health { get; set; }
    public Dictionary<string, DestinationState> Destinations { get; init; } = new(StringComparer.Ordinal);
}

public sealed class DestinationState
{
    public string? PlaylistId { get; set; }
    public string? PendingName { get; set; }
    public Dictionary<string, string> Matches { get; set; } = new(StringComparer.Ordinal);
    public PlaylistSyncResult? LastSuccessfulSync { get; set; }
    public PlaylistRefreshFailure? RefreshFailure { get; set; }
}

public sealed class SnapshotStore(string directory, int listId)
{
    private readonly string _path = Path.Combine(directory, $"{listId}.json");

    public ImportListState Read()
    {
        try
        {
            // On Windows readers must allow the writer's atomic rename.
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<ImportListState>(file) ?? throw new InvalidDataException("The sync state is empty.");
        }
        catch (FileNotFoundException) { return new ImportListState(); }
        catch (DirectoryNotFoundException) { return new ImportListState(); }
    }

    public void Write(ImportListState state)
    {
        Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, state);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static string DestinationKey(Uri uri, string username) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri + "\n" + username)));
}

public sealed class PlaylistRefresh(IPlaylistSource spotify, INavidrome navidrome, SnapshotStore store, Action<string> report,
    Func<IEnumerable<SpotifyTrack>, IReadOnlyDictionary<string, LidarrCatalogTrack[]>>? readLidarrCatalog = null,
    MusicBrainzClient? musicBrainz = null)
{
    public ImportEntry[] Run(IEnumerable<string> ids, MonitorMode monitor, bool featured, string destinationKey,
        string owner, string prefix, bool isPublic, double threshold, ImportResolver? resolver = null)
    {
        var state = store.Read();
        state.LastFetchedUtc = DateTime.UtcNow;
        var entries = new List<ImportEntry>();
        var albumLookup = new NavidromeAlbumLookup(navidrome);
        var recordingLookup = new RecordingLookup(spotify, musicBrainz, state, report);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!state.Playlists.TryGetValue(id, out var playlist))
            {
                playlist = new PlaylistState();
                state.Playlists.Add(id, playlist);
            }

            if (!playlist.Destinations.TryGetValue(destinationKey, out var destination))
            {
                destination = new DestinationState();
                playlist.Destinations.Add(destinationKey, destination);
            }

            PlaylistSnapshot snapshot;
            try
            {
                snapshot = spotify.ReadPlaylist(id);
            }
            catch (Exception ex) when (IsSourceFailure(ex))
            {
                report($"Could not read Spotify playlist {id} ({ex.GetType().Name}).");
                var previous = playlist.Health ?? new PlaylistHealth(playlist.Snapshot?.Name ?? id, null, null, false, false, 0);
                playlist.Health = previous with { SpotifyFailed = true };
                destination.RefreshFailure = PlaylistRefreshFailure.Spotify;
                store.Write(state);
                continue;
            }

            playlist.Snapshot = snapshot;
            var unresolved = 0;
            if (monitor == MonitorMode.SpecificAlbum)
            {
                var resolved = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var track in snapshot.Tracks)
                {
                    if (!resolved.TryGetValue(track.Id, out var album))
                    {
                        album = track.Album ?? state.Albums.GetValueOrDefault(track.Id);
                        if (string.IsNullOrWhiteSpace(album))
                        {
                            try { album = spotify.ReadAlbum(track.Id); }
                            catch (Exception ex) when (IsSourceFailure(ex))
                            {
                                report($"Could not read Spotify track {track.Id} ({ex.GetType().Name}).");
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(album))
                        {
                            state.Albums[track.Id] = album;
                        }
                        resolved.Add(track.Id, album);
                    }

                    if (string.IsNullOrWhiteSpace(album))
                    {
                        unresolved++;
                    }
                }

                snapshot = snapshot with { Tracks = snapshot.Tracks.Select(track => track with { Album = resolved[track.Id] }).ToArray() };
                playlist.Snapshot = snapshot;
            }

            playlist.Imports.Clear();
            playlist.Health = new PlaylistHealth(snapshot.Name, null, snapshot.Tracks.Length, false, false, unresolved);
            store.Write(state);

            try
            {
                var result = Synchronize(snapshot, destination, owner, prefix, isPublic, threshold, albumLookup,
                    recordingLookup, () => store.Write(state));
                destination.LastSuccessfulSync = result;
                destination.RefreshFailure = null;
                playlist.Health = playlist.Health with { Available = snapshot.Tracks.Count(track => result.MatchedAlbums.ContainsKey(track.Id)) };
            }
            catch (Exception ex) when (IsSourceFailure(ex))
            {
                report($"Could not sync Spotify playlist {id} to Navidrome ({ex.GetType().Name}).");
                playlist.Health = playlist.Health with { NavidromeFailed = true };
                destination.RefreshFailure = PlaylistRefreshFailure.Navidrome;
            }

            foreach (var track in snapshot.Tracks.DistinctBy(track => track.Id))
            {
                var specific = monitor == MonitorMode.SpecificAlbum;
                if (specific && string.IsNullOrWhiteSpace(track.Album))
                {
                    playlist.Imports[track.Id] = [new(track.Artists[0], null, LookupStatus.AlbumUnknown)];
                    continue;
                }

                var artists = !specific && featured ? track.Artists : track.Artists.Take(1);
                var requests = artists.Select(artist => new ImportEntry(artist, specific ? track.Album : null));
                if (resolver is null)
                    entries.AddRange(requests);
                else
                    playlist.Imports[track.Id] = requests.Select(request => resolver.Resolve(request, entries)).ToArray();
            }

            var failures = playlist.Imports.Values.SelectMany(items => items)
                .Where(item => item.Status != LookupStatus.AlbumUnknown && ImportLookup.IsFailure(item.Status))
                .Distinct().Count();
            playlist.Health = playlist.Health with { LookupFailures = failures };
            store.Write(state);
        }

        return entries.DistinctBy(entry => (entry.Artist.ToUpperInvariant(), entry.Album?.ToUpperInvariant())).ToArray();
    }

    private PlaylistSyncResult Synchronize(PlaylistSnapshot snapshot, DestinationState destination, string owner, string prefix, bool isPublic,
        double threshold, NavidromeAlbumLookup albumLookup, RecordingLookup recordingLookup, Action save)
    {
        var recordings = (destination.LastSuccessfulSync?.Snapshot.Tracks ?? [])
            .Where(track => track.RecordingId is not null)
            .DistinctBy(track => track.Id)
            .ToDictionary(track => track.Id, track => track.RecordingId!.Value, StringComparer.Ordinal);
        var uniqueTracks = snapshot.Tracks.DistinctBy(track => track.Id).Select(ApplyRecording).ToArray();
        var matches = uniqueTracks.ToDictionary(track => track.Id, track => FindSong(track, destination, threshold),
            StringComparer.Ordinal);
        MatchThroughAlbums();

        var songs = snapshot.Tracks.Select(track => matches[track.Id]).OfType<NavSong>().Select(song => song.Id).ToList();
        var accepted = matches.Where(match => match.Value is not null).ToArray();
        destination.Matches = accepted.ToDictionary(match => match.Key, match => match.Value!.Id, StringComparer.Ordinal);
        var existing = destination.PlaylistId is { } knownId ? navidrome.GetPlaylist(knownId) : null;
        if (existing is null && destination.PendingName is { } pending)
        {
            var staged = navidrome.GetPlaylists().SingleOrDefault(list => list.Name == pending && list.Owner == owner);
            if (staged is not null)
            {
                existing = navidrome.GetPlaylist(staged.Id) ?? throw new InvalidDataException("Navidrome staging playlist disappeared.");
                destination.PlaylistId = existing.Id;
                destination.PendingName = null;
                save();
            }
        }

        if (existing is null)
        {
            destination.PendingName ??= $"[Spotify sync pending] {Guid.NewGuid():N}";
            save();
            destination.PlaylistId = navidrome.CreatePlaylist(destination.PendingName, songs);
            destination.PendingName = null;
            save();
        }
        else
        {
            if (existing.Owner != owner)
            {
                throw new InvalidDataException("The mapped playlist belongs to another Navidrome user.");
            }

            if (songs.Count > 0 && !(existing.Entries ?? []).Select(song => song.Id).SequenceEqual(songs))
            {
                navidrome.ReplaceSongs(existing.Id, songs);
            }
        }

        var syncedAt = DateTimeOffset.UtcNow;
        var comment = $"{SpotifyHtmlSource.PlaylistUrl(snapshot.Id)} · {songs.Count}/{snapshot.Tracks.Length} tracks available · last sync {syncedAt:yyyy-MM-dd HH:mm} UTC";
        if (snapshot.TrackLimit is { } trackLimit)
        {
            comment += $" · {trackLimit.Describe()}";
        }

        if (songs.Count == 0 && existing?.Entries is { Length: > 0 })
        {
            comment += " · Previous tracks retained";
        }

        navidrome.UpdateMetadata(destination.PlaylistId!, prefix + snapshot.Name, comment, isPublic);
        return new PlaylistSyncResult(snapshot with { Tracks = snapshot.Tracks.Select(ApplyRecording).ToArray() }, syncedAt,
            accepted.ToDictionary(match => match.Key, match => match.Value!.Album, StringComparer.Ordinal));

        SpotifyTrack ApplyRecording(SpotifyTrack track) =>
            recordings.TryGetValue(track.Id, out var recording) ? track with { RecordingId = recording } : track;

        void MatchThroughAlbums()
        {
            if (readLidarrCatalog is null)
            {
                return;
            }

            var unmatched = uniqueTracks.Where(track => matches[track.Id] is null).ToArray();
            if (unmatched.Length == 0)
            {
                return;
            }

            var catalog = readLidarrCatalog(unmatched);
            foreach (var track in unmatched)
            {
                if (!catalog.TryGetValue(TrackMatcher.Normalize(track.Artists[0]), out var candidates))
                {
                    continue;
                }

                matches[track.Id] = MatchAlbumSongs(track, candidates);
                if (matches[track.Id] is not null || track.RecordingId is not null)
                {
                    continue;
                }

                if (recordingLookup.FindRecording(track, candidates) is { } recording)
                {
                    recordings[track.Id] = recording;
                    var verified = track with { RecordingId = recording };
                    matches[track.Id] = FindSong(verified, destination, threshold) ?? MatchAlbumSongs(verified, candidates);
                }
                else if (LidarrCatalog.FindRecordingForTitle(track, candidates) is { } alternateRecording)
                {
                    matches[track.Id] = MatchAlbumSongs(track with { RecordingId = alternateRecording }, candidates);
                }
            }
        }

        NavSong? MatchAlbumSongs(SpotifyTrack track, LidarrCatalogTrack[] candidates)
        {
            var songs = LidarrCatalog.MatchAlbums(track, candidates).Where(match => match.HasFile)
                .SelectMany(match => albumLookup.FindSongs(match.Album.Title));
            return TrackMatcher.Match(track, songs, threshold);
        }
    }

    private NavSong? FindSong(SpotifyTrack track, DestinationState destination, double threshold)
    {
        var cachedId = destination.Matches.GetValueOrDefault(track.Id);
        var cached = cachedId is null ? null : navidrome.GetSong(cachedId);
        var match = cached is null ? null : TrackMatcher.Match(track, [cached], threshold);
        match ??= TrackMatcher.Match(track, navidrome.Search(TrackMatcher.Query(track)), threshold);
        return match is null && TrackMatcher.AlternateQuery(track) is { } alternate
            ? TrackMatcher.Match(track, navidrome.Search(alternate), threshold)
            : match;
    }

    public static bool IsSourceFailure(Exception ex) => ex is IOException or InvalidDataException or HttpRequestException or JsonException or
        OperationCanceledException or System.Text.RegularExpressions.RegexMatchTimeoutException;
}
