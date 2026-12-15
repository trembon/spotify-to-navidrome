using System.Net;

namespace SpotifyNavidrome;

public enum LookupStatus { Pending, Existing, Resolved, AlbumUnknown, AlbumNotFound, ArtistNotFound, Failed }

public sealed record ImportLookup(string Artist, string? Album, LookupStatus Status)
{
    public static bool IsFailure(LookupStatus status) => status is LookupStatus.AlbumUnknown or
        LookupStatus.AlbumNotFound or LookupStatus.ArtistNotFound or LookupStatus.Failed;
}

public sealed record MetadataIds(string? ArtistId, string? AlbumId = null);

// One instance per list refresh. Cache failures too, so duplicates cannot exhaust the retry budget.
public sealed class ImportResolver(
    Func<ImportEntry, MetadataIds?> local,
    Func<ImportEntry, IEnumerable<MetadataIds>> search,
    Action<string> warn,
    Action retryDelay,
    Func<Exception, HttpStatusCode?>? providerStatus = null)
{
    private readonly Dictionary<(string, string?), (LookupStatus Status, MetadataIds? Ids)> _cache = new();

    public ImportLookup Resolve(ImportEntry request, List<ImportEntry> entries)
    {
        var key = (request.Artist.ToUpperInvariant(), request.Album?.ToUpperInvariant());
        if (!_cache.TryGetValue(key, out var result))
        {
            result = Lookup(request);
            _cache.Add(key, result);
            if (result.Ids is { } ids)
            {
                entries.Add(request with { ArtistId = ids.ArtistId, AlbumId = ids.AlbumId });
            }
        }

        return new ImportLookup(request.Artist, request.Album, result.Status);
    }

    private (LookupStatus, MetadataIds?) Lookup(ImportEntry request)
    {
        var description = request.Album is null ? request.Artist : $"{request.Artist} / {request.Album}";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var existing = local(request);
                var ids = existing ?? search(request).FirstOrDefault();
                if (ids is null)
                {
                    warn($"Lidarr lookup for {description} returned no results.");
                    return (request.Album is null ? LookupStatus.ArtistNotFound : LookupStatus.AlbumNotFound, null);
                }

                if (!Valid(ids.ArtistId) || (request.Album is not null && !Valid(ids.AlbumId)))
                {
                    warn($"Lidarr lookup for {description} returned incomplete MusicBrainz IDs.");
                    return (LookupStatus.Failed, null);
                }

                return (existing is null ? LookupStatus.Resolved : LookupStatus.Existing, ids);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
            {
                // Providers can wrap HTTP errors or throw their own exceptions. Do not log request URLs.
                var cause = ex.GetBaseException();
                var status = (cause as HttpRequestException)?.StatusCode ?? providerStatus?.Invoke(cause);
                var reason = status is { } code ? $"HTTP {(int)code}" : cause.GetType().Name;
                var retry = attempt == 0 && (status is null
                    ? cause is TimeoutException or OperationCanceledException or HttpRequestException or WebException
                        or IOException or System.Net.Sockets.SocketException
                    : status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError);
                warn($"Lidarr lookup for {description} failed ({reason})." +
                    (retry ? " Retrying once." : " Deferred until the next refresh."));
                if (!retry) return (LookupStatus.Failed, null);
                retryDelay();
            }
        }

        static bool Valid(string? id) => Guid.TryParse(id, out var value) && value != Guid.Empty;
    }
}
