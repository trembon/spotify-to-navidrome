using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SpotifyNavidrome;

public sealed record NavSong(string Id, string? Title, string? Artist, string? AlbumArtist, string? Album, int Duration,
    string? MusicBrainzId = null);

public sealed record NavAlbum(string Id, string? Name);
public sealed record NavPlaylist(string Id, string? Name, string? Comment, string? Owner, bool Public,
    [property: JsonPropertyName("entry")] NavSong[]? Entries);

public interface INavidrome
{
    void Ping();
    NavSong[] Search(string query);
    NavAlbum[] SearchAlbums(string query);
    NavSong[] GetAlbumSongs(string id);
    NavSong? GetSong(string id);
    NavPlaylist? GetPlaylist(string id);
    NavPlaylist[] GetPlaylists();
    string CreatePlaylist(string name, IReadOnlyList<string> songs);
    void ReplaceSongs(string id, IReadOnlyList<string> songs);
    void UpdateMetadata(string id, string name, string comment, bool isPublic);
}

public sealed class SubsonicClient(HttpClient http, Uri baseUri, string user, string password) : INavidrome
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static Uri? ServerUri(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Host.Length == 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return null;
        }

        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public void Ping() => Call("ping");

    public NavSong[] Search(string query) => Read<NavSong[]>(Call("search3",
        [("query", query), ("artistCount", "0"), ("albumCount", "0"), ("songCount", "20")]), "searchResult3", "song") ?? [];

    public NavAlbum[] SearchAlbums(string query) => Read<NavAlbum[]>(Call("search3",
        [("query", query), ("artistCount", "0"), ("albumCount", "20"), ("songCount", "0")]), "searchResult3", "album") ?? [];

    public NavSong[] GetAlbumSongs(string id) =>
        Read<NavSong[]>(Call("getAlbum", [("id", id)], allowMissing: true), "album", "song") ?? [];

    public NavSong? GetSong(string id) => Read<NavSong>(Call("getSong", [("id", id)], allowMissing: true), "song");

    public NavPlaylist? GetPlaylist(string id) => Read<NavPlaylist>(Call("getPlaylist", [("id", id)], allowMissing: true), "playlist");

    public NavPlaylist[] GetPlaylists() => Read<NavPlaylist[]>(Call("getPlaylists"), "playlists", "playlist") ?? [];

    public string CreatePlaylist(string name, IReadOnlyList<string> songs) =>
        Read<NavPlaylist>(Call("createPlaylist", SongParameters("name", name, songs)), "playlist")?.Id
        ?? throw new InvalidDataException("Navidrome did not return the created playlist ID.");

    public void ReplaceSongs(string id, IReadOnlyList<string> songs) => Call("createPlaylist", SongParameters("playlistId", id, songs));

    public void UpdateMetadata(string id, string name, string comment, bool isPublic) => Call("updatePlaylist",
        [("playlistId", id), ("name", name), ("comment", comment), ("public", isPublic ? "true" : "false")]);

    private static IEnumerable<(string, string)> SongParameters(string key, string value, IReadOnlyList<string> songs) =>
        new[] { (key, value) }.Concat(songs.Select(id => ("songId", id)));

    private JsonElement Call(string endpoint, IEnumerable<(string Name, string Value)>? parameters = null, bool allowMissing = false)
    {
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var token = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(password + salt)));
        (string Name, string Value)[] auth = [("u", user), ("t", token), ("s", salt), ("v", "1.16.1"), ("c", "lidarr-spotify"), ("f", "json")];
        using var body = new FormUrlEncodedContent(auth.Concat(parameters ?? []).Select(pair =>
            new KeyValuePair<string, string>(pair.Name, pair.Value)));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, $"rest/{endpoint}.view")) { Content = body };
        using var reply = http.Send(request);
        if (!reply.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Navidrome {endpoint} returned HTTP {(int)reply.StatusCode}.");
        }

        using var stream = reply.Content.ReadAsStream();
        using var json = JsonDocument.Parse(stream);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("subsonic-response", out var response) || response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"Navidrome {endpoint} returned an invalid response.");
        }

        if (status.GetString() == "ok")
        {
            return response.Clone();
        }

        var code = response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
            error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
        if (allowMissing && code == 70)
        {
            return default;
        }

        throw new InvalidDataException($"Navidrome {endpoint} failed (Subsonic error {code}).");
    }

    private static T? Read<T>(JsonElement value, params string[] path)
    {
        foreach (var property in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out value))
            {
                return default;
            }
        }

        return value.Deserialize<T>(JsonOptions);
    }
}

internal sealed class NavidromeAlbumLookup(INavidrome navidrome)
{
    private readonly Dictionary<string, NavAlbum[]> _albums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NavSong[]> _songs = new(StringComparer.Ordinal);

    public IEnumerable<NavSong> FindSongs(string? title)
    {
        var key = TrackMatcher.Normalize(title);
        if (key.Length == 0)
        {
            yield break;
        }

        if (!_albums.TryGetValue(key, out var albums))
        {
            albums = navidrome.SearchAlbums(title!).Where(album =>
                !string.IsNullOrWhiteSpace(album.Id) && TrackMatcher.Normalize(album.Name) == key).ToArray();
            _albums.Add(key, albums);
        }

        foreach (var album in albums)
        {
            if (!_songs.TryGetValue(album.Id, out var songs))
            {
                songs = navidrome.GetAlbumSongs(album.Id);
                _songs.Add(album.Id, songs);
            }

            foreach (var song in songs)
            {
                yield return song;
            }
        }
    }
}

public static partial class TrackMatcher
{
    internal const int MaximumDurationDifferenceMs = 10000;

    public static NavSong? Match(SpotifyTrack track, IEnumerable<NavSong> candidates, double threshold)
    {
        return candidates.Where(song => !string.IsNullOrWhiteSpace(song.Id)).DistinctBy(song => song.Id)
            .Select(song =>
            {
                var durationDifference = DurationDifferenceMs(track.DurationMs, song.Duration * 1000L);
                return (Song: song, Score: Score(track, song, durationDifference), DurationDifference: durationDifference);
            })
            .Where(item => item.Score >= threshold)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.DurationDifference ?? long.MaxValue)
            .ThenBy(item => item.Song.Id, StringComparer.Ordinal)
            .Select(item => item.Song)
            .FirstOrDefault();
    }

    public static string Query(SpotifyTrack track) => $"{track.Artists[0]} {SearchTitle(track)}";

    internal static string? AlternateQuery(SpotifyTrack track)
    {
        var title = SearchTitle(track);
        var alternate = PartNumber().Replace(title, match =>
            match.Value.Equals("Part", StringComparison.OrdinalIgnoreCase) ? "Pt." : "Part");
        return alternate == title ? null : $"{track.Artists[0]} {alternate}";
    }

    private static double Score(SpotifyTrack track, NavSong song, long? durationDifference)
    {
        var sameTrack = track.RecordingId is { } recordingId
            ? Guid.TryParse(song.MusicBrainzId, out var actual) && actual == recordingId
            : HasMatchingTitle(track.Title, song.Title) &&
                track.Artists.Any(artist => Normalize(artist) == Normalize(song.Artist) || Normalize(artist) == Normalize(song.AlbumArtist));
        if (!sameTrack)
        {
            return -1;
        }

        if (durationDifference is > MaximumDurationDifferenceMs)
        {
            return -1;
        }

        var album = Normalize(track.Album);
        return 0.85 + (durationDifference is <= 3000 ? 0.10 : 0) +
            (album.Length > 0 && album == Normalize(song.Album) ? 0.05 : 0);
    }

    internal static string? CollaborationTitle(SpotifyTrack track)
    {
        var title = track.Title.TrimEnd();
        var credit = title.LastIndexOf(" (with ", StringComparison.OrdinalIgnoreCase);
        if (credit <= 0 || !title.EndsWith(')'))
        {
            return null;
        }

        var guest = Normalize(title[(credit + 7)..^1]);
        return guest.Length > 0 && track.Artists.Skip(1).Any(artist => Normalize(artist) == guest)
            ? title[..credit] : null;
    }

    private static string SearchTitle(SpotifyTrack track) =>
        UndecoratedTitle((track.RecordingId is not null ? CollaborationTitle(track) : null) ?? track.Title);

    internal static bool HasMatchingTitle(string source, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var sourceTitle = PartNumber().Replace(source, "Part");
        var candidateTitle = PartNumber().Replace(candidate, "Part");
        var normalized = Normalize(UndecoratedTitle(sourceTitle));
        return normalized.Length > 0 && normalized == Normalize(UndecoratedTitle(candidateTitle)) &&
            VersionKey(sourceTitle) == VersionKey(candidateTitle);
    }

    internal static long? DurationDifferenceMs(int source, long candidate) =>
        source > 0 && candidate > 0 ? Math.Abs(source - candidate) : null;

    private static string UndecoratedTitle(string title) => RemasterSuffix().Replace(FeaturedCredit().Replace(title, ""), "").Trim();

    private static string VersionKey(string title) => string.Join(' ', VersionSuffix().Matches(RemasterSuffix().Replace(title, ""))
        .Select(match => Normalize(match.Groups["tag"].Value)).Distinct().Order(StringComparer.Ordinal));

    internal static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return "";
        }

        var builder = new StringBuilder();
        foreach (var rune in input.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                builder.Append(Rune.ToLowerInvariant(rune));
            }
            else if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.DashPunctuation)
            {
                builder.Append(' ');
            }
        }

        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    [GeneratedRegex(@"\s*[\[(](?:feat\.?|ft\.?|featuring)\s+[^)\]]+[)\]]|\s+[-–—]\s+(?:feat\.?|ft\.?|featuring)\s+.+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FeaturedCredit();

    [GeneratedRegex(@"\s+(?:[-–—]\s+|[\[(])?(?:\d{4}\s+(?:[-–—]\s+)?)?remaster(?:ed)?(?:\s+\d{4})?[)\]]?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemasterSuffix();

    [GeneratedRegex(@"\b(?:pt\.?|part)(?=\s+\d+\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartNumber();

    [GeneratedRegex(@"(?:[\[(]|\s[-–—]\s)\s*(?<tag>[^)\]]*\b(?:live|acoustic|remix|edit|demo|instrumental|karaoke|version)\b[^)\]]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffix();
}
