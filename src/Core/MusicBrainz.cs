using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace SpotifyNavidrome;

public sealed record CachedMusicBrainzRelease(Guid? ReleaseId, DateTimeOffset ExpiresAt);

public sealed class MusicBrainzClient(HttpClient http)
{
    private readonly object _requestLock = new();
    private long? _lastRequest;

    internal Guid? FindRelease(string albumUrl)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://musicbrainz.org/ws/2/url?resource={Uri.EscapeDataString(albumUrl)}&inc=release-rels&fmt=json");
        request.Headers.UserAgent.ParseAdd("spotify-to-navidrome (+https://github.com/trembon/spotify-to-navidrome)");
        request.Headers.Accept.ParseAdd("application/json");

        lock (_requestLock)
        {
            if (_lastRequest is { } start)
            {
                var remaining = TimeSpan.FromSeconds(1) - Stopwatch.GetElapsedTime(start);
                if (remaining > TimeSpan.Zero)
                {
                    Thread.Sleep((int)Math.Ceiling(remaining.TotalMilliseconds));
                }
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _lastRequest = Stopwatch.GetTimestamp();
            using var response = http.Send(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(response.Content.ReadAsStream(timeout.Token));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("resource", out var resource) ||
                resource.ValueKind != JsonValueKind.String || resource.GetString() != albumUrl ||
                !root.TryGetProperty("relations", out var relations) || relations.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("MusicBrainz returned unexpected album relationship data.");
            }

            var releases = new HashSet<Guid>();
            foreach (var relation in relations.EnumerateArray())
            {
                if (relation.ValueKind != JsonValueKind.Object || !relation.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String || type.GetString() != "free streaming")
                {
                    continue;
                }

                if (!relation.TryGetProperty("release", out var release) || release.ValueKind != JsonValueKind.Object ||
                    !release.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(id.GetString(), out var releaseId) || releaseId == Guid.Empty)
                {
                    throw new InvalidDataException("MusicBrainz returned an invalid release ID.");
                }

                releases.Add(releaseId);
            }

            return releases.Count == 1 ? releases.Single() : null;
        }
    }
}

internal sealed class RecordingLookup(IPlaylistSource spotify, MusicBrainzClient? musicBrainz, ImportListState state,
    Action<string> report)
{
    private const int MaximumRequests = 3;
    private readonly HashSet<string> _attemptedPositions = new(StringComparer.Ordinal);
    private int _requests;
    private bool _serviceFailed;

    public Guid? FindRecording(SpotifyTrack track, LidarrCatalogTrack[] candidates)
    {
        if (musicBrainz is null || TrackMatcher.CollaborationTitle(track) is not { } baseTitle ||
            !candidates.Any(candidate => candidate.HasFile && TrackMatcher.HasMatchingTitle(baseTitle, candidate.Title) &&
                TrackMatcher.DurationDifferenceMs(track.DurationMs, candidate.DurationMs) is <= TrackMatcher.MaximumDurationDifferenceMs) ||
            FindPosition(track.Id) is not { } position || FindRelease(position.AlbumUrl) is not { } releaseId)
        {
            return null;
        }

        var recordings = candidates.Where(candidate => candidate.ReleaseId == releaseId &&
                candidate.TrackNumber == position.TrackNumber &&
                (position.DiscNumber is null || candidate.DiscNumber == position.DiscNumber) &&
                (TrackMatcher.HasMatchingTitle(baseTitle, candidate.Title) || TrackMatcher.HasMatchingTitle(track.Title, candidate.Title)) &&
                TrackMatcher.DurationDifferenceMs(track.DurationMs, candidate.DurationMs) is not > TrackMatcher.MaximumDurationDifferenceMs)
            .Select(candidate => candidate.RecordingId)
            .Distinct()
            .Take(2)
            .ToArray();
        return recordings is [var recording] ? recording : null;
    }

    private SpotifyAlbumPosition? FindPosition(string trackId)
    {
        if (state.AlbumPositions.TryGetValue(trackId, out var cached))
        {
            return cached;
        }

        if (!_attemptedPositions.Add(trackId))
        {
            return null;
        }

        try
        {
            var position = spotify.ReadAlbumPosition(trackId);
            if (position is not null)
            {
                state.AlbumPositions[trackId] = position;
            }

            return position;
        }
        catch (Exception ex) when (PlaylistRefresh.IsSourceFailure(ex))
        {
            report($"Could not read the album position for Spotify track {trackId} ({ex.GetType().Name}).");
            return null;
        }
    }

    private Guid? FindRelease(string albumUrl)
    {
        if (state.MusicBrainzReleases.TryGetValue(albumUrl, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.ReleaseId;
        }

        if (_serviceFailed || _requests >= MaximumRequests)
        {
            return null;
        }

        _requests++;
        try
        {
            var release = musicBrainz!.FindRelease(albumUrl);
            state.MusicBrainzReleases[albumUrl] = new CachedMusicBrainzRelease(release,
                DateTimeOffset.UtcNow.AddDays(release is null ? 7 : 30));
            return release;
        }
        catch (Exception ex) when (PlaylistRefresh.IsSourceFailure(ex))
        {
            _serviceFailed = true;
            var reason = ex switch
            {
                HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
                HttpRequestException request => request.HttpRequestError.ToString(),
                OperationCanceledException => "request timed out",
                _ => ex.GetType().Name
            };
            report($"MusicBrainz album lookup failed ({reason}). Continuing this refresh with cached data.");
            return null;
        }
    }
}
