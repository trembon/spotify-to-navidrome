namespace SpotifyNavidrome;

public sealed record LidarrCatalogTrack(string? Title, int DurationMs, LidarrCatalogAlbum Album, bool HasFile,
    Guid? RecordingId = null, Guid? ReleaseId = null, int TrackNumber = 0, int DiscNumber = 0);
public sealed record LidarrCatalogAlbum(int Id, string? Title, Guid? ForeignAlbumId);

internal sealed record LidarrAlbumMatch(LidarrCatalogAlbum Album, bool HasFile);

internal static class LidarrCatalog
{
    public static Guid? FindRecordingForTitle(SpotifyTrack track, IEnumerable<LidarrCatalogTrack> candidates)
    {
        if (track.RecordingId is not null)
        {
            return null;
        }

        var recordings = candidates.Where(candidate => candidate.RecordingId is { } id && id != Guid.Empty &&
                HasCompatibleDuration(track, candidate) && TrackMatcher.HasMatchingTitle(track.Title, candidate.Title))
            .Select(candidate => candidate.RecordingId)
            .Distinct()
            .Take(2)
            .ToArray();
        return recordings is [var recording] ? recording : null;
    }

    public static LidarrAlbumMatch[] MatchAlbums(SpotifyTrack track, IEnumerable<LidarrCatalogTrack> candidates,
        Guid? alternateRecording = null) =>
        candidates.Where(candidate => HasCompatibleDuration(track, candidate) &&
                (track.RecordingId is { } id ? candidate.RecordingId == id :
                    TrackMatcher.HasMatchingTitle(track.Title, candidate.Title) ||
                    (alternateRecording is { } recording && candidate.RecordingId == recording)))
            .GroupBy(candidate => (candidate.Album.ForeignAlbumId,
                LocalId: candidate.Album.ForeignAlbumId is null ? candidate.Album.Id : 0))
            .Select(group => new LidarrAlbumMatch(group.MinBy(candidate => candidate.Album.Id)!.Album,
                group.Any(candidate => candidate.HasFile)))
            .OrderByDescending(match => match.HasFile)
            .ThenBy(match => match.Album.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(match => match.Album.Id)
            .ToArray();

    private static bool HasCompatibleDuration(SpotifyTrack track, LidarrCatalogTrack candidate) =>
        TrackMatcher.DurationDifferenceMs(track.DurationMs, candidate.DurationMs) is not > TrackMatcher.MaximumDurationDifferenceMs;
}
