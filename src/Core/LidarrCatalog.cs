namespace SpotifyNavidrome;

public sealed record LidarrCatalogTrack(string? Title, int DurationMs, LidarrCatalogAlbum Album, bool HasFile);
public sealed record LidarrCatalogAlbum(int Id, string? Title, Guid? ForeignAlbumId);

internal sealed record LidarrAlbumMatch(LidarrCatalogAlbum Album, bool HasFile);

internal static class LidarrCatalog
{
    public static LidarrAlbumMatch[] MatchAlbums(SpotifyTrack track, IEnumerable<LidarrCatalogTrack> candidates) =>
        candidates.Where(candidate => TrackMatcher.HasMatchingTitle(track.Title, candidate.Title) &&
                TrackMatcher.DurationDifferenceMs(track.DurationMs, candidate.DurationMs) is not > TrackMatcher.MaximumDurationDifferenceMs)
            .GroupBy(candidate => (candidate.Album.ForeignAlbumId,
                LocalId: candidate.Album.ForeignAlbumId is null ? candidate.Album.Id : 0))
            .Select(group => new LidarrAlbumMatch(group.MinBy(candidate => candidate.Album.Id)!.Album,
                group.Any(candidate => candidate.HasFile)))
            .OrderByDescending(match => match.HasFile)
            .ThenBy(match => match.Album.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.Album.Id)
            .ToArray();
}
