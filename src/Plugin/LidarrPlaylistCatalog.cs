using System.Globalization;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Music;

namespace SpotifyNavidrome.Lidarr;

internal sealed class LidarrPlaylistCatalog(IArtistService artists, IMainDatabase database)
{
    private readonly Lazy<Dictionary<string, Artist>> _artists =
        new(() => PlaylistStatusReport.UniqueArtists(artists.GetAllArtists(), artist => artist.Name));

    public Dictionary<string, LidarrCatalogTrack[]> Read(IEnumerable<SpotifyTrack> tracks)
    {
        var artistNames = tracks.Select(track => TrackMatcher.Normalize(track.Artists[0]))
            .Distinct(StringComparer.Ordinal)
            .Where(name => _artists.Value.ContainsKey(name))
            .ToArray();
        var artistIds = artistNames.Select(name => _artists.Value[name].ArtistMetadataId).Distinct();

        // Lidarr's artist-track service filters by selected release, while a catalog match can be on any stored release.
        var catalog = artistIds.Chunk(500).SelectMany(batch => database.QueryJoined<Track, AlbumRelease, Album>(
                new SqlBuilder(database.DatabaseType)
                    .Join<Track, AlbumRelease>((track, release) => track.AlbumReleaseId == release.Id)
                    .Join<AlbumRelease, Album>((release, album) => release.AlbumId == album.Id)
                    .Where<Track>(track => batch.Contains(track.ArtistMetadataId)),
                (track, release, album) =>
                {
                    track.Album = album;
                    track.AlbumRelease = release;
                    return track;
                }))
            .ToLookup(track => track.ArtistMetadataId, track =>
            {
                var album = track.Album;
                var release = track.AlbumRelease.Value;
                int.TryParse(track.TrackNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var trackNumber);
                return new LidarrCatalogTrack(track.Title, track.Duration,
                    new LidarrCatalogAlbum(album.Id, album.Title, MusicBrainzId(album.ForeignAlbumId)), track.HasFile,
                    MusicBrainzId(track.ForeignRecordingId), MusicBrainzId(release.ForeignReleaseId), trackNumber, track.MediumNumber);
            });

        return artistNames.ToDictionary(name => name, name => catalog[_artists.Value[name].ArtistMetadataId].ToArray(),
            StringComparer.Ordinal);
    }

    private static Guid? MusicBrainzId(string? value) => Guid.TryParse(value, out var id) && id != Guid.Empty ? id : null;
}
