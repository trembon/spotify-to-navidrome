using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;

namespace SpotifyNavidrome.Lidarr;

internal sealed class LidarrMetadata(IArtistService artists, IAlbumService albums,
    ISearchForNewArtist artistSearch, ISearchForNewAlbum albumSearch)
{
    private readonly Lazy<Dictionary<string, Artist>> _artists = new(() =>
        artists.GetAllArtists().GroupBy(artist => artist.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase));
    private readonly Dictionary<int, List<Album>> _albums = new();

    public MetadataIds? Local(ImportEntry request)
    {
        if (!_artists.Value.TryGetValue(request.Artist, out var artist)) return null;
        if (request.Album is null) return new MetadataIds(artist.ForeignArtistId);
        if (!_albums.TryGetValue(artist.Id, out var records))
        {
            records = albums.GetAlbumsByArtist(artist.Id);
            _albums.Add(artist.Id, records);
        }

        var matches = records.Where(item => string.Equals(item.Title, request.Album, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches.Length == 1 ? new MetadataIds(artist.ForeignArtistId, matches[0].ForeignAlbumId) : null;
    }

    public IEnumerable<MetadataIds> Search(ImportEntry request) => request.Album is null
        ? artistSearch.SearchForNewArtist(request.Artist).Select(artist => new MetadataIds(artist.ForeignArtistId))
        : albumSearch.SearchForNewAlbum(request.Album, request.Artist)
            .Select(album => new MetadataIds(album.ArtistMetadata?.Value?.ForeignArtistId, album.ForeignAlbumId));
}
