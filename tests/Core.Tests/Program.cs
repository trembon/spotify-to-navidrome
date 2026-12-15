using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SpotifyNavidrome;

const string listId = "AAAAAAAAAAAAAAAAAAAAAA";
const string trackId = "BBBBBBBBBBBBBBBBBBBBBB";
const string missingId = "CCCCCCCCCCCCCCCCCCCCCC";
var track = new SpotifyTrack(trackId, "Une chanson (feat. Guest) - 2011 Remaster", ["Élodie", "Guest"], 210000);
var song = new NavSong("local", "Une chanson", "Elodie", null, "First Album", 210);
var missing = new SpotifyTrack(missingId, "Other Song", ["Someone"], 180000);
var fixture = new PlaylistSnapshot(listId, "Source", [track, missing, track]);

Equal(listId, SpotifyHtmlSource.PlaylistId($" https://open.spotify.com/playlist/{listId}?si=test "));
Equal(listId, SpotifyHtmlSource.PlaylistId($"https://open.spotify.com/intl-sv/playlist/{listId}"));
Equal(listId, SpotifyHtmlSource.PlaylistId(listId));
Equal(null, SpotifyHtmlSource.PlaylistId($"https://open.spotify.com.example.org/playlist/{listId}"));
Equal(null, SpotifyHtmlSource.PlaylistId($"https://other@open.spotify.com/playlist/{listId}"));

var row = new { uri = $"spotify:track:{trackId}", title = "First Track", subtitle = "Earth, Wind & Fire,\u00a0Guest", duration = 210000 };
string Html(int count, int? total = null, bool hasMore = false) => "<script type='application/json' id='__NEXT_DATA__'>" + JsonSerializer.Serialize(new
{
    props = new { pageProps = new { state = new { data = new
    {
        entity = new
        {
            uri = $"spotify:playlist:{listId}", title = "Playlist", totalCount = total, hasMore,
            trackList = Enumerable.Range(1, count).Select(position => row with { title = $"Track {position}" })
        }
    } } } }
}) + "</script>";

var parsed = SpotifyHtmlSource.ParsePlaylist(listId, Html(2));
Equal(2, parsed.Tracks.Length);
Sequence(["Earth, Wind & Fire", "Guest"], parsed.Tracks[0].Artists);
Equal(trackId, parsed.Tracks[1].Id);
Equal(100, SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => 100).Tracks.Length);
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => 109));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => 282));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(100)));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(0)));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, "blocked"));
Equal(null, SpotifyHtmlSource.ParsePlaylist(listId, Html(2), allowFirst100Tracks: true).TrackLimit);
Equal(null, SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => 100, allowFirst100Tracks: true).TrackLimit);
var limited = SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => 282, allowFirst100Tracks: true);
Equal(new PlaylistTrackLimit(282), limited.TrackLimit);
Sequence(Enumerable.Range(1, 100).Select(position => $"Track {position}").ToArray(), limited.Tracks.Select(item => item.Title));
var oversized = SpotifyHtmlSource.ParsePlaylist(listId, Html(101, total: 282), allowFirst100Tracks: true);
Equal(limited.TrackLimit, oversized.TrackLimit);
Sequence(limited.Tracks.Select(item => item.Title).ToArray(), oversized.Tracks.Select(item => item.Title));
Equal(new PlaylistTrackLimit(null),
    SpotifyHtmlSource.ParsePlaylist(listId, Html(100, total: 100), allowFirst100Tracks: true).TrackLimit);
Equal(new PlaylistTrackLimit(null),
    SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => throw new HttpRequestException(), allowFirst100Tracks: true).TrackLimit);
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(100), () => 99, allowFirst100Tracks: true));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(99, total: 282), allowFirst100Tracks: true));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(99, hasMore: true), allowFirst100Tracks: true));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, Html(0), allowFirst100Tracks: true));
Throws<InvalidDataException>(() => SpotifyHtmlSource.ParsePlaylist(listId, "blocked", allowFirst100Tracks: true));
Equal("Rock & Roll", SpotifyHtmlSource.ParseTrackAlbum("""
    <meta content="Artist · Rock &amp; Roll · Song · 2026" property="og:description">
    <meta name="music:album" content="https://open.spotify.com/album/DDDDDDDDDDDDDDDDDDDDDD">
    """));
Equal(new SpotifyAlbumPosition("https://open.spotify.com/album/4gwfCCNRxAB1P62hlDCelM", 4, null),
    SpotifyHtmlSource.ParseAlbumPosition("""
        <meta name="music:album" content="https://open.spotify.com/album/4gwfCCNRxAB1P62hlDCelM?si=test">
        <meta name="music:album:track" content="4">
        """));
Equal(new SpotifyAlbumPosition("https://open.spotify.com/album/4gwfCCNRxAB1P62hlDCelM", 4, 2),
    SpotifyHtmlSource.ParseAlbumPosition("""
        <meta property="music:album" content="https://open.spotify.com/album/4gwfCCNRxAB1P62hlDCelM">
        <meta name="music:album:track" content="4">
        <meta name="music:album:disc" content="2">
        """));
Equal(null, SpotifyHtmlSource.ParseAlbumPosition("""
    <meta name="music:album" content="https://open.spotify.com@malicious.example/album/4gwfCCNRxAB1P62hlDCelM">
    <meta name="music:album:track" content="4">
    """));

Equal(song, TrackMatcher.Match(track, [song], .85));
Equal(song, TrackMatcher.Match(track with { Album = "Other Release" }, [song], .85));
var otherRelease = song with { Id = "another", Album = "Other" };
Equal(otherRelease, TrackMatcher.Match(track, [song, otherRelease], .85));
Equal(otherRelease, TrackMatcher.Match(track, [otherRelease, song], .85));
Equal(song, TrackMatcher.Match(track, [otherRelease with { Duration = 211 }, song], .85));
Equal(null, TrackMatcher.Match(track, [song with { Title = "Une chanson (Live)" }], .85));
Equal(null, TrackMatcher.Match(track, [song with { Duration = 230 }], .85));
Equal(null, TrackMatcher.Match(track with { DurationMs = 215000 }, [song], .9));
Equal(song, TrackMatcher.Match(track with { Album = "First Album" }, [song, otherRelease], .85));

var ironMan = new SpotifyTrack("iron-man", "Iron Man - 2012 - Remaster", ["Black Sabbath"], 350000);
var ironOriginal = new NavSong("original", "Iron Man", "Black Sabbath", null, "Paranoid", 350);
Equal("Black Sabbath Iron Man", TrackMatcher.Query(ironMan));
Equal(ironOriginal, TrackMatcher.Match(ironMan, [ironOriginal], .85));
Equal(null, TrackMatcher.Match(ironMan with { Title = "Iron Man - 2012" }, [ironOriginal], .85));
Equal(null, TrackMatcher.Match(ironMan with { Title = "Iron Man - feat. Guest (Live) - 2012 - Remaster" }, [ironOriginal], .85));
foreach (var version in new[] { "Live", "Edit", "Remix" })
{
    var versioned = ironMan with { Title = $"Iron Man ({version}) - 2012 - Remaster" };
    Equal(null, TrackMatcher.Match(versioned, [ironOriginal], .85));
    var correspondingVersion = ironOriginal with { Title = $"Iron Man ({version})" };
    Equal(correspondingVersion, TrackMatcher.Match(versioned, [correspondingVersion], .85));
}

var paranoid = new SpotifyTrack("paranoid", "Paranoid - 2012 - Remaster", ["Black Sabbath"], 168000, "Paranoid (Remaster)");
var paranoidOriginal = new NavSong("paranoid-original", "Paranoid", "Black Sabbath", null, "Backtrackin’", 166);
Equal("Black Sabbath Paranoid", TrackMatcher.Query(paranoid));
Equal(paranoidOriginal, TrackMatcher.Match(paranoid, [paranoidOriginal], .85));

var brick = new SpotifyTrack("brick", "Another Brick in the Wall, Pt. 2", ["Pink Floyd"], 238000);
var brickOriginal = new NavSong("brick-original", "Another Brick in the Wall, Part 2", "Pink Floyd", null, "8-Tracks", 234);
Equal(brickOriginal, TrackMatcher.Match(brick, [brickOriginal], .85));
Equal(brickOriginal, TrackMatcher.Match(brick with { Title = "Another Brick in the Wall, Pt 2" }, [brickOriginal], .85));
Equal(null, TrackMatcher.Match(brick, [brickOriginal with { Title = "Another Brick in the Wall, Part 1" }], .85));
Equal(null, TrackMatcher.Match(brick, [brickOriginal with { Duration = 249 }], .85));
Equal(null, TrackMatcher.Match(brick, [brickOriginal with { Artist = "Cover band" }], .85));

var directory = Directory.CreateTempSubdirectory("spotify-navidrome-tests-");
try
{
    var store = new SnapshotStore(directory.FullName, 1);
    var source = new FakeSpotify(fixture);
    var nav = new FakeNavidrome { Song = song };
    var changes = new PlaylistRefresh(source, nav, store, _ => { });
    ImportEntry[] Run(MonitorMode mode, bool featured = false) => changes.Run([listId, listId], mode, featured,
        "destination", "owner", "[Spotify] ", true, .85);

    nav.FailAfterCreate = true;
    Sequence([new("Élodie"), new("Someone")], Run(MonitorMode.EntireArtist));
    Equal(1, source.PlaylistReads);
    Equal(true, store.Read().Playlists[listId].Health!.NavidromeFailed);
    var pending = store.Read().Playlists[listId].Destinations["destination"];
    Equal(null, pending.LastSuccessfulSync);
    Equal(PlaylistRefreshFailure.Navidrome, pending.RefreshFailure);
    Sequence([new("Élodie"), new("Guest"), new("Someone")], Run(MonitorMode.None, true));
    Equal(1, nav.Creates);
    Equal(0, nav.Replacements);
    Sequence(["local", "local"], nav.Playlist!.Entries!.Select(song => song.Id));
    Equal("[Spotify] Source", nav.Playlist.Name);
    Equal(true, nav.Playlist.Public);
    Equal(2, store.Read().Playlists[listId].Health!.Available);
    var firstSuccess = store.Read().Playlists[listId].Destinations["destination"].LastSuccessfulSync!;
    Equal("First Album", firstSuccess.MatchedAlbums[trackId]);

    source.Fail = true;
    Equal(0, Run(MonitorMode.EntireArtist).Length);
    Equal(true, store.Read().Playlists[listId].Health!.SpotifyFailed);
    Equal(3, store.Read().Playlists[listId].Snapshot!.Tracks.Length);
    var stale = store.Read().Playlists[listId].Destinations["destination"];
    Equal(PlaylistRefreshFailure.Spotify, stale.RefreshFailure);
    Equal(firstSuccess.SyncedAt, stale.LastSuccessfulSync!.SyncedAt);
    Equal(firstSuccess.MatchedAlbums[trackId], stale.LastSuccessfulSync.MatchedAlbums[trackId]);
    changes.Run([listId], MonitorMode.None, false, "another destination", "owner", "[Spotify] ", true, .85);
    Equal(null, store.Read().Playlists[listId].Destinations["another destination"].LastSuccessfulSync);
    Equal(0, nav.Replacements);

    source.Fail = false;
    source.Snapshot = fixture with { Tracks = [missing] };
    nav.Song = null;
    nav.FailMetadata = true;
    Run(MonitorMode.EntireArtist);
    var failedUpdate = store.Read().Playlists[listId].Destinations["destination"];
    Equal(PlaylistRefreshFailure.Navidrome, failedUpdate.RefreshFailure);
    Equal(firstSuccess.SyncedAt, failedUpdate.LastSuccessfulSync!.SyncedAt);
    Sequence([trackId, missingId, trackId], failedUpdate.LastSuccessfulSync.Snapshot.Tracks.Select(item => item.Id));

    source.Snapshot = fixture;
    nav.FailMetadata = false;
    Run(MonitorMode.EntireArtist);
    Equal(0, nav.Replacements);
    Equal(0, store.Read().Playlists[listId].Health!.Available);
    Equal(0, store.Read().Playlists[listId].Destinations["destination"].Matches.Count);
    Equal(null, store.Read().Playlists[listId].Destinations["destination"].RefreshFailure);

    nav.Song = song with { Id = "replacement" };
    nav.Other = new NavSong("added", "Other Song", "Someone", null, null, 180);
    Sequence([new("Élodie", "First Album")], Run(MonitorMode.SpecificAlbum));
    Equal(2, source.AlbumReads);
    Equal(1, store.Read().Playlists[listId].Health!.UnresolvedAlbums);
    Equal(3, store.Read().Playlists[listId].Health!.Available);
    Sequence(["replacement", "added", "replacement"], nav.Playlist.Entries!.Select(song => song.Id));
    Run(MonitorMode.SpecificAlbum);
    Equal(3, source.AlbumReads);
    Equal(1, nav.Replacements);

    var secondBrick = brick with { Id = "brick-other-edition" };
    var alternateTrack = brick with { Id = "alternate-query", Title = "Another Song, Part 2" };
    var alternateSong = brickOriginal with { Id = "alternate-song", Title = "Another Song, Pt. 2" };
    var albumNav = new FakeNavidrome
    {
        Song = alternateSong,
        SearchHandler = query => query == "Pink Floyd Another Song, Pt. 2" ? [alternateSong] : [],
        Albums = [new("same", "8-Tracks"), new("unrelated", "8-Tracks Tribute"), new("backtrackin", paranoidOriginal.Album)],
        AlbumTracks = { ["same"] = [brickOriginal], ["backtrackin"] = [paranoidOriginal] }
    };
    var albumStore = new SnapshotStore(directory.FullName, 2);
    var albumSource = new FakeSpotify(fixture with { Tracks = [brick, alternateTrack, secondBrick, paranoid, brick] });
    var albumRefresh = new PlaylistRefresh(albumSource, albumNav, albumStore, _ => { }, unmatched =>
    {
        Sequence([brick.Id, secondBrick.Id, paranoid.Id], unmatched.Select(item => item.Id));
        return new Dictionary<string, LidarrCatalogTrack[]>
        {
            ["pink floyd"] =
            [
                new(brickOriginal.Title, 234000, new(1, "8‐Tracks", null), true),
                new(brickOriginal.Title, 234000, new(2, "Unimported", null), false)
            ],
            ["black sabbath"] = [new(paranoidOriginal.Title, 166000, new(3, paranoidOriginal.Album, null), true)]
        };
    });
    albumRefresh.Run([listId], MonitorMode.EntireArtist, false, "destination", "owner", "[Spotify] ", true, .85);
    Sequence([brickOriginal.Id, alternateSong.Id, brickOriginal.Id, paranoidOriginal.Id, brickOriginal.Id],
        albumNav.Playlist!.Entries!.Select(item => item.Id));
    Sequence(["8‐Tracks", "Backtrackin’"], albumNav.AlbumSearches);
    Sequence(["same", "backtrackin"], albumNav.AlbumsOpened);
    Equal(4, albumStore.Read().Playlists[listId].Destinations["destination"].LastSuccessfulSync!.MatchedAlbums.Count);

    var reportSnapshot = fixture with
    {
        Name = "<Chill & Mix>",
        Tracks = [track with { Title = "<script>alert(1)</script>", Album = "Original single" },
            missing with { Title = "Óther Song (feat. Guest) - 2011 Remaster" },
            missing with { Id = "DDDDDDDDDDDDDDDDDDDDDD", Title = "Other Song (Live)" },
            missing with { Id = "EEEEEEEEEEEEEEEEEEEEEE", Artists = ["Ambiguous", "Someone"] },
            missing with { Id = "FFFFFFFFFFFFFFFFFFFFFF", DurationMs = 180001 },
            missing with { Id = "GGGGGGGGGGGGGGGGGGGGGG", Title = "Unknown Length" },
            missing with { Id = "HHHHHHHHHHHHHHHHHHHHHH", Artists = ["Unknown", "Someone"] },
            missing with { Id = "IIIIIIIIIIIIIIIIIIIIII", Artists = ["Empty Catalog"] }, track, ironMan]
    };
    var report = new ReportPlaylist("List & friends", listId, null, new DestinationState
    {
        LastSuccessfulSync = firstSuccess with { Snapshot = reportSnapshot }
    }, SubsonicClient.ServerUri(" https://lidarr.example.test/tools&music/lidarr "));
    var artists = PlaylistStatusReport.UniqueArtists(["Someone", "Ambiguous", "Ámbiguous", "Empty Catalog", "Black Sabbath"], name => name);
    var albumId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    var sameTitleId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdee");
    var imported = new LidarrCatalogAlbum(1, "Parent & Album", albumId);
    var sameTitle = new LidarrCatalogAlbum(2, "Parent & Album", sameTitleId);
    var earlier = new LidarrCatalogAlbum(3, "An <Earlier> Album", null);
    var catalogOnly = new LidarrCatalogAlbum(4, "Catalog only", null);
    var catalog = artists.ToDictionary(artist => artist.Key, artist => artist.Value switch
    {
        "Someone" => new LidarrCatalogTrack[] { new("Other Song", 170000, imported, false),
            new("Other Song", 170000, imported, true), new("Other Song", 170000, sameTitle, false),
            new("Other Song", 170000, earlier, false), new("Unknown Length", 0, catalogOnly, false),
            new("Other Song", 191000, new(5, "Wrong duration", null), true) },
        "Black Sabbath" => [new("Iron Man", 350000, new(6, "Paranoid", null), true)],
        _ => []
    });
    PlaylistStatusReport.Write(directory.FullName, [report], catalog);
    var reportPath = Path.Combine(directory.FullName, PlaylistStatusReport.FileName);
    var html = File.ReadAllText(reportPath);
    Equal(true, html.Contains("List &amp; friends") && html.Contains("&lt;Chill &amp; Mix&gt;") &&
        html.Contains("&lt;script&gt;alert(1)&lt;/script&gt;") && !html.Contains("<script>alert(1)</script>"));
    Equal(true, html.Contains("<th scope=\"col\">Lidarr album</th>"));
    Equal(false, html.Contains("Spotify release") || html.Contains("Navidrome release") ||
        html.Contains("Original single") || html.Contains("First Album") || html.Contains("Wrong duration"));
    var albumUrl = $"https://lidarr.example.test/tools&amp;music/lidarr/album/{albumId}";
    var sameTitleUrl = $"https://lidarr.example.test/tools&amp;music/lidarr/album/{sameTitleId}";
    const string fileBadge = " <span class=\"lidarr-file\">· File in Lidarr</span>";
    Equal(true, html.Contains($"<li><a href=\"{albumUrl}\">Parent &amp; Album</a>{fileBadge}</li></ul>" +
        "<details class=\"more-albums\"><summary><span class=\"show-more\">Show more (2)</span>" +
        "<span class=\"show-less\">Show less</span></summary><ul class=\"lidarr-albums\">" +
        $"<li>An &lt;Earlier&gt; Album</li><li><a href=\"{sameTitleUrl}\">Parent &amp; Album</a></li>"));
    Equal(1, html.Split($"href=\"{albumUrl}\"").Length - 1);
    Equal(1, html.Split("<details class=\"more-albums\">").Length - 1);
    Equal(true, html.Contains("<li>Catalog only</li>"));
    Equal(true, html.Contains($"<li>Paranoid{fileBadge}</li>"));
    Equal(7, html.Split("<td>—</td>").Length - 1);
    Equal(true, html.Contains("<details class=\"playlist\" open><summary>") && html.Contains("</summary><p class=\"spotify-link\">"));
    Equal(true, html.Contains("<option value=\"missing-lidarr\">Artist in Lidarr · Track missing from Lidarr</option>"));
    Equal(true, html.Contains("<option value=\"lidarr-file\">File in Lidarr · No Navidrome match</option>"));
    Equal(true, html.Contains("<option value=\"missing\">Cataloged in Lidarr · No file imported · No Navidrome match</option>"));
    Sequence(["found", "lidarr-file", "missing-lidarr", "unmatched", "missing-lidarr", "missing", "unmatched", "missing-lidarr", "found", "lidarr-file"],
        html.Split("<tr data-status=\"").Skip(1).Select(part => part.Split('"')[0]));
    Throws<IOException>(() => PlaylistStatusReport.Write(directory.FullName, FailingReport(report), catalog));
    Equal(html, File.ReadAllText(reportPath));
    Equal(0, directory.GetFiles("*.tmp").Length);

    var pendingReport = new ReportPlaylist("Pending list", listId, new PlaylistState { Snapshot = fixture }, null);
    var staleReport = report with { LidarrWebUri = null, Destination = new DestinationState
    {
        RefreshFailure = PlaylistRefreshFailure.Spotify,
        LastSuccessfulSync = report.Destination!.LastSuccessfulSync
    } };
    PlaylistStatusReport.Write(directory.FullName, [staleReport, pendingReport], catalog);
    var multiple = File.ReadAllText(reportPath);
    Equal(2, multiple.Split("<details class=\"playlist\"><summary>").Length - 1);
    Equal(false, multiple.Contains("<details class=\"playlist\" open>"));
    Equal(true, multiple.Contains("<strong>Stale</strong> · 2/10 found in Navidrome") && multiple.Contains("Spotify refresh failed."));
    Equal(true, multiple.Contains($"<li>Parent &amp; Album{fileBadge}</li>"));
    Equal(false, multiple.Contains("/album/"));
    Equal(true, multiple.Contains("<strong>Pending</strong> · Waiting for a successful sync · 3 tracks"));
    Equal(3, multiple.Split("<tr data-status=\"pending\">").Length - 1);
    VerifyImports(directory.FullName);
    VerifyRecordingFallback(directory.FullName, listId);
    VerifyAlternateRecordingTitles(directory.FullName, listId);
}
finally { directory.Delete(recursive: true); }

Console.WriteLine("Passed parser, matcher, monitoring, refresh, recovery, and playlist report checks.");

static void VerifyAlternateRecordingTitles(string directory, string playlistId)
{
    const string destination = "destination";
    const string albumId = "silver-side-up";
    var recording = Guid.Parse("5d789be8-fedf-4ddb-a429-0977731fb9ab");
    var otherRecording = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
    var track = new SpotifyTrack("nickelback", "How You Remind Me", ["Nickelback"], 223000);
    var album = new LidarrCatalogAlbum(1, "Silver Side Up", null);
    var single = new LidarrCatalogAlbum(2, "How You Remind Me", null);
    var plainTitle = new LidarrCatalogTrack(track.Title, 224000, single, false, recording);
    var imported = new LidarrCatalogTrack("How You Remind Me (- LP mix)", 223000, album, true, recording);
    var indexed = new NavSong("lp-mix", imported.Title, "Nickelback", null, album.Title, 223, recording.ToString());
    var catalog = new Dictionary<string, LidarrCatalogTrack[]> { ["nickelback"] = [plainTitle, imported] };
    var nav = new FakeNavidrome { Albums = [new(albumId, album.Title)] };
    var source = new FakeSpotify(new PlaylistSnapshot(playlistId, "Nickelback", [track]));
    var store = new SnapshotStore(directory, 10);
    var refresh = new PlaylistRefresh(source, nav, store, _ => { }, _ => catalog);

    nav.AlbumTracks[albumId] = [];
    Equal(true, SyncAndReadReport("lidarr-file", null).Contains($"<li>{album.Title} <span class=\"lidarr-file\">"));

    var goldMix = indexed with { Id = "gold-mix", Title = "How You Remind Me (Gold mix)", MusicBrainzId = otherRecording.ToString() };
    nav.AlbumTracks[albumId] = [goldMix, indexed with { MusicBrainzId = null }];
    SyncAndReadReport("lidarr-file", null);

    nav.AlbumTracks[albumId] = [goldMix, indexed with { Duration = 234 }];
    SyncAndReadReport("lidarr-file", null);

    nav.AlbumTracks[albumId] = [goldMix, indexed];
    SyncAndReadReport("lidarr-file", null, .96);
    SyncAndReadReport("found", indexed.Id);
    Sequence([indexed.Id], nav.Playlist!.Entries!.Select(entry => entry.Id));

    // A later catalog entry can make the local title ambiguous, even after a successful sync.
    catalog["nickelback"] = [plainTitle, imported, plainTitle with { RecordingId = otherRecording }];
    SyncAndReadReport("missing", null);

    nav.Song = indexed with { Id = "exact-title", Title = track.Title, MusicBrainzId = null };
    SyncAndReadReport("found", nav.Song.Id);

    string SyncAndReadReport(string status, string? songId, double threshold = .85)
    {
        refresh.Run([playlistId], MonitorMode.EntireArtist, false, destination, "owner", "", true, threshold);
        var state = store.Read().Playlists[playlistId].Destinations[destination];
        Equal(songId, state.Matches.GetValueOrDefault(track.Id));
        Equal(null, state.LastSuccessfulSync!.Snapshot.Tracks[0].RecordingId);
        PlaylistStatusReport.Write(directory, [new ReportPlaylist("List", playlistId, null, state)], catalog);
        var html = File.ReadAllText(Path.Combine(directory, PlaylistStatusReport.FileName));
        Equal(true, html.Contains($"<tr data-status=\"{status}\">"));
        return html;
    }
}

static void VerifyRecordingFallback(string directory, string playlistId)
{
    const string albumUrl = "https://open.spotify.com/album/4gwfCCNRxAB1P62hlDCelM";
    const string secondPlaylist = "XXXXXXXXXXXXXXXXXXXXXX";
    var duetId = Guid.Parse("57ca78f3-12b8-4e59-9e8e-b4b639a9d523");
    var soloId = Guid.Parse("635a10e6-7e5b-46d2-9109-3cd2d5684640");
    var release = Guid.Parse("65f5be99-1bf8-42af-a53a-de1f5e3211ea");
    var sibling = Guid.Parse("eb7de1d0-6081-4ae1-a877-d7bb68b7ce6a");
    var duet = new SpotifyTrack("0MUXBhPUDF8or0kfQ0EHwV", "Rein Me In (with Olivia Dean)", ["Sam Fender", "Olivia Dean"], 340000);
    var album = new LidarrCatalogAlbum(1, "People Watching", null);
    var candidates = new LidarrCatalogTrack[]
    {
        new("Rein Me In", 339000, album, true, soloId, release, 8, 1),
        new("Wild Long Lie", 364000, album, true, null, release, 4, 1),
        new("Rein Me In", 339000, album, false, duetId, release, 4, 2),
        new("Rein Me In", 340000, album, true, duetId, sibling, 4, 2),
        new(duet.Title, 340000, album, false, Guid.NewGuid(), Guid.NewGuid(), 15, 1)
    };
    var catalog = new Dictionary<string, LidarrCatalogTrack[]> { ["sam fender"] = candidates };
    var duetSong = new NavSong("duet", "Rein Me In", "Sam Fender", null, album.Title, 340, duetId.ToString());
    var soloSong = duetSong with { Id = "solo", Duration = 339, MusicBrainzId = soloId.ToString() };
    var source = new FakeSpotify(new PlaylistSnapshot(playlistId, "Duet", [duet]))
    {
        Positions = { [duet.Id] = new(albumUrl, 4, null) }
    };
    var nav = new FakeNavidrome
    {
        Albums = [new("album", album.Title)],
        AlbumTracks = { ["album"] = [soloSong] },
        SearchHandler = _ => [soloSong]
    };
    var stateStore = new SnapshotStore(directory, 3);
    using var handler = new FakeMusicBrainz(album => MusicBrainzReply(album, release));
    using var http = new HttpClient(handler);
    var refresh = new PlaylistRefresh(source, nav, stateStore, _ => { }, _ => catalog, new MusicBrainzClient(http));
    var beforeLookup = DateTimeOffset.UtcNow;
    refresh.Run([playlistId], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
    var stored = stateStore.Read();
    var savedRelease = stored.MusicBrainzReleases[albumUrl];
    Equal(release, savedRelease.ReleaseId);
    Equal(true, savedRelease.ExpiresAt >= beforeLookup.AddDays(30) &&
        savedRelease.ExpiresAt <= DateTimeOffset.UtcNow.AddDays(30));
    var state = stored.Playlists[playlistId].Destinations["destination"];
    Equal(duetId, state.LastSuccessfulSync!.Snapshot.Tracks[0].RecordingId);
    Equal(0, state.LastSuccessfulSync.MatchedAlbums.Count);
    Equal(0, nav.Playlist!.Entries!.Length);
    Sequence([albumUrl], handler.Requests);
    PlaylistStatusReport.Write(directory, [new ReportPlaylist("List", playlistId, null, state)], catalog);
    Equal(true, File.ReadAllText(Path.Combine(directory, PlaylistStatusReport.FileName))
        .Contains("<tr data-status=\"lidarr-file\">"));

    // A different Spotify ID on the same release reuses the saved album mapping.
    var secondDuet = duet with { Id = "another-spotify-track" };
    source.Snapshot = source.Snapshot with { Tracks = [duet, secondDuet] };
    source.Positions[secondDuet.Id] = source.Positions[duet.Id];
    nav.AlbumTracks["album"] = [soloSong, duetSong];
    using var restartedHandler = new FakeMusicBrainz(_ => throw new InvalidOperationException("The saved mapping should be used."));
    using var restartedHttp = new HttpClient(restartedHandler);
    new PlaylistRefresh(source, nav, stateStore, _ => { }, _ => catalog, new MusicBrainzClient(restartedHttp))
        .Run([playlistId], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
    Sequence(["duet", "duet"], nav.Playlist.Entries!.Select(entry => entry.Id));
    Equal(0, restartedHandler.Requests.Count);
    Equal(1, source.PositionReads.Count(id => id == duet.Id));

    var qualifying = Enumerable.Range(1, 4).Select(number => duet with { Id = $"eligible-{number}" }).ToArray();
    var derived = new FakeSpotify(new PlaylistSnapshot(playlistId, "One", [.. qualifying[..2], duet with { Id = "uncredited", Artists = ["Sam Fender"] }]));
    derived.Playlists[secondPlaylist] = new PlaylistSnapshot(secondPlaylist, "Two", [qualifying[0], .. qualifying[2..]]);
    for (var index = 0; index < qualifying.Length; index++)
    {
        derived.Positions[qualifying[index].Id] = new($"https://open.spotify.com/album/{new string((char)('A' + index), 22)}", 4, null);
    }

    var cacheStore = new SnapshotStore(directory, 4);
    using var noMatchHandler = new FakeMusicBrainz(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
    using var noMatchHttp = new HttpClient(noMatchHandler);
    beforeLookup = DateTimeOffset.UtcNow;
    new PlaylistRefresh(derived, new FakeNavidrome(), cacheStore, _ => { }, _ => catalog, new MusicBrainzClient(noMatchHttp))
        .Run([playlistId, secondPlaylist], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
    Sequence(qualifying[..3].Select(item => derived.Positions[item.Id].AlbumUrl).ToArray(), noMatchHandler.Requests);
    for (var index = 1; index < noMatchHandler.RequestTimes.Count; index++)
    {
        Equal(true, Stopwatch.GetElapsedTime(noMatchHandler.RequestTimes[index - 1], noMatchHandler.RequestTimes[index]) >=
            TimeSpan.FromSeconds(1));
    }
    var misses = cacheStore.Read().MusicBrainzReleases.Values;
    Equal(3, misses.Count);
    Equal(true, misses.All(entry => entry.ReleaseId is null && entry.ExpiresAt >= beforeLookup.AddDays(7) &&
        entry.ExpiresAt <= DateTimeOffset.UtcNow.AddDays(7)));
    Equal(false, derived.PositionReads.Contains("uncredited"));
    using var nextHandler = new FakeMusicBrainz(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
    using var nextHttp = new HttpClient(nextHandler);
    new PlaylistRefresh(derived, new FakeNavidrome(), cacheStore, _ => { }, _ => catalog, new MusicBrainzClient(nextHttp))
        .Run([playlistId, secondPlaylist], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
    Sequence([derived.Positions[qualifying[3].Id].AlbumUrl], nextHandler.Requests);

    var expiredState = cacheStore.Read();
    var expired = DateTimeOffset.UtcNow.AddMinutes(-1);
    var firstUrl = derived.Positions[qualifying[0].Id].AlbumUrl;
    var secondUrl = derived.Positions[qualifying[1].Id].AlbumUrl;
    expiredState.MusicBrainzReleases[firstUrl] = new CachedMusicBrainzRelease(release, expired);
    expiredState.MusicBrainzReleases[secondUrl] = new CachedMusicBrainzRelease(null, expired);
    cacheStore.Write(expiredState);
    using var expiredHandler = new FakeMusicBrainz(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
    using var expiredHttp = new HttpClient(expiredHandler);
    new PlaylistRefresh(derived, new FakeNavidrome(), cacheStore, _ => { }, _ => catalog, new MusicBrainzClient(expiredHttp))
        .Run([playlistId, secondPlaylist], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
    Sequence([firstUrl, secondUrl], expiredHandler.Requests);

    VerifyLookupFailure(5, "HTTP 503", _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    VerifyLookupFailure(11, "HTTP 429", _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
    VerifyLookupFailure(12, "request timed out", _ => throw new TaskCanceledException("Simulated MusicBrainz timeout."));
    VerifyLookupFailure(13, "NameResolutionError",
        _ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "Simulated DNS failure."));

    var ambiguousSource = new FakeSpotify(new PlaylistSnapshot(playlistId, "Ambiguous", [duet]))
    {
        Positions = { [duet.Id] = new(albumUrl, 4, null) }
    };
    VerifyUnresolved(6, album => MusicBrainzReply(album, release, sibling), candidates, 1);
    VerifyUnresolved(7, album => MusicBrainzReply(album, release),
        [.. candidates, new("Rein Me In", 340000, album, true, soloId, release, 4, 1)], 1);
    VerifyUnresolved(8, album => MusicBrainzReply(album, release),
        candidates.Select(candidate => candidate with { HasFile = false }).ToArray(), 0);

    using var ordinaryHandler = new FakeMusicBrainz(_ => throw new InvalidOperationException("The ordinary match should win."));
    using var ordinaryHttp = new HttpClient(ordinaryHandler);
    var ordinaryNav = new FakeNavidrome { Song = duetSong with { Title = duet.Title } };
    new PlaylistRefresh(ambiguousSource, ordinaryNav, new SnapshotStore(directory, 9), _ => { }, _ => catalog,
        new MusicBrainzClient(ordinaryHttp)).Run([playlistId], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
    Equal(0, ordinaryHandler.Requests.Count);
    Sequence(["duet"], ordinaryNav.Playlist!.Entries!.Select(entry => entry.Id));

    void VerifyLookupFailure(int storeId, string reason, Func<string, HttpResponseMessage> respond)
    {
        var failures = new List<string>();
        var failureStore = new SnapshotStore(directory, storeId);
        using var failureHandler = new FakeMusicBrainz(respond);
        using var failureHttp = new HttpClient(failureHandler);
        new PlaylistRefresh(derived, new FakeNavidrome(), failureStore, failures.Add, _ => catalog, new MusicBrainzClient(failureHttp))
            .Run([playlistId, secondPlaylist], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
        Sequence([$"MusicBrainz album lookup failed ({reason}). Continuing this refresh with cached data."], failures);
        Sequence([firstUrl], failureHandler.Requests);
        var failedState = failureStore.Read();
        Equal(0, failedState.MusicBrainzReleases.Count);
        Equal(2, failedState.Playlists.Values.Count(playlist => playlist.Destinations["destination"].LastSuccessfulSync is not null));

        var retrySource = new FakeSpotify(new PlaylistSnapshot(playlistId, "Retry", [qualifying[0]]));
        using var retryHandler = new FakeMusicBrainz(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var retryHttp = new HttpClient(retryHandler);
        new PlaylistRefresh(retrySource, new FakeNavidrome(), failureStore, _ => { }, _ => catalog, new MusicBrainzClient(retryHttp))
            .Run([playlistId], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
        Sequence([firstUrl], retryHandler.Requests);
    }

    void VerifyUnresolved(int storeId, Func<string, HttpResponseMessage> respond, LidarrCatalogTrack[] rows, int calls)
    {
        using var unresolvedHandler = new FakeMusicBrainz(respond);
        using var unresolvedHttp = new HttpClient(unresolvedHandler);
        var unresolvedStore = new SnapshotStore(directory, storeId);
        var unresolvedNav = new FakeNavidrome { Song = soloSong };
        new PlaylistRefresh(ambiguousSource, unresolvedNav, unresolvedStore, _ => { },
            _ => new Dictionary<string, LidarrCatalogTrack[]> { ["sam fender"] = rows }, new MusicBrainzClient(unresolvedHttp))
            .Run([playlistId], MonitorMode.EntireArtist, false, "destination", "owner", "", true, .85);
        var result = unresolvedStore.Read().Playlists[playlistId].Destinations["destination"].LastSuccessfulSync!;
        Equal(null, result.Snapshot.Tracks[0].RecordingId);
        Equal(0, result.MatchedAlbums.Count);
        Equal(calls, unresolvedHandler.Requests.Count);
    }
}

static HttpResponseMessage MusicBrainzReply(string album, params Guid[] releases) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(new
    {
        resource = album,
        relations = releases.Select(id => new { type = "free streaming", release = new { id } })
    }))
};

static void VerifyImports(string directory)
{
    var artist = Guid.NewGuid().ToString();
    var album = Guid.NewGuid().ToString();
    var warnings = new List<string>();
    var searches = new List<string>();
    var delays = 0;
    var outage = true;
    var local = new MetadataIds(Guid.NewGuid().ToString());
    ImportResolver Resolver() => new(request => request.Artist == "Wham" ? local : null, request =>
    {
        searches.Add(request.Artist);
        return request.Artist switch
        {
            "Broken" when outage => throw new HttpRequestException("private URL", null, HttpStatusCode.InternalServerError),
            "Timeout" => throw new TimeoutException(),
            "Invalid" => throw new JsonException(),
            "Incomplete" => [new(null, album)],
            "Missing" => [],
            _ => [new(artist, request.Album is null ? null : album), new(Guid.NewGuid().ToString(), album)]
        };
    }, warnings.Add, () => delays++);

    var entries = new List<ImportEntry>();
    var resolver = Resolver();
    Equal(LookupStatus.Existing, resolver.Resolve(new("Wham"), entries).Status);
    Equal(0, searches.Count);
    Equal(local.ArtistId, entries.Single().ArtistId);
    Equal(LookupStatus.Resolved, resolver.Resolve(new("Wham!"), entries).Status);
    Equal(artist, entries.Last().ArtistId);
    Equal(LookupStatus.ArtistNotFound, resolver.Resolve(new("Missing"), entries).Status);
    Equal(LookupStatus.AlbumNotFound, resolver.Resolve(new("Missing", "Album"), entries).Status);
    Equal(LookupStatus.Failed, resolver.Resolve(new("Invalid"), entries).Status);
    Equal(LookupStatus.Failed, resolver.Resolve(new("Incomplete", "Album"), entries).Status);
    Equal(0, delays);
    Equal(LookupStatus.Failed, resolver.Resolve(new("Timeout"), entries).Status);
    Equal(1, delays);
    Equal(2, entries.Count);

    var store = new SnapshotStore(directory, 901);
    File.WriteAllText(Path.Combine(directory, "901.json"), """{"Playlists":{"one":{"Health":{"Name":"Old"}}}}""");
    Equal(0, store.Read().Playlists["one"].Imports.Count);
    var source = new FakeSpotify(new PlaylistSnapshot("one", "Winter", [
        new("a", "Last Christmas", ["Wham!"], 1000, "LAST CHRISTMAS"),
        new("b", "Outage", ["Broken"], 1000, "<Bad & Album>"),
        new("c", "After", ["Other"], 1000, "After"),
        new("d", "Unknown", ["Unknown"], 1000)
    ]));
    source.Playlists["two"] = source.Snapshot with { Id = "two" };
    var refresh = new PlaylistRefresh(source, new FakeNavidrome(), store, warnings.Add);
    ImportEntry[] Run() => refresh.Run(["one", "two"], MonitorMode.SpecificAlbum, false, "owner",
        "owner", "", true, .85, Resolver());
    searches.Clear();
    Sequence([new("Wham!", "LAST CHRISTMAS", artist, album), new("Other", "After", artist, album)], Run());
    Sequence(["Wham!", "Broken", "Broken", "Other"], searches);
    Equal(2, delays);
    Equal(false, warnings.Any(message => message.Contains("private URL")));
    Equal(2, warnings.Count(message => message.Contains("HTTP 500")));
    var state = store.Read().Playlists["one"];
    Equal(1, state.Health!.LookupFailures);
    Equal(1, state.Health.UnresolvedAlbums);
    Equal(LookupStatus.Failed, store.Read().Playlists["two"].Imports["b"].Single().Status);
    PlaylistStatusReport.Write(directory, [new ReportPlaylist("List", "one", state, state.Destinations["owner"],
        CommandFailure: "Shared Lidarr import batch failed.")], new Dictionary<string, LidarrCatalogTrack[]>());
    var html = File.ReadAllText(Path.Combine(directory, PlaylistStatusReport.FileName));
    foreach (var label in new[] { "Lookup failed · &lt;Bad &amp; Album&gt;", "2 unresolved lookups",
        "Shared Lidarr import batch failed.", "data-import=\"Resolved\"", "data-import=\"AlbumUnknown\"", "id=\"import-status\"" })
        Equal(true, html.Contains(label));
    var stale = new DestinationState
    {
        RefreshFailure = PlaylistRefreshFailure.Navidrome,
        LastSuccessfulSync = new PlaylistSyncResult(source.Snapshot with { Tracks = [source.Snapshot.Tracks[0]] },
            DateTimeOffset.UtcNow, new())
    };
    PlaylistStatusReport.Write(directory, [new ReportPlaylist("List", "one", state, stale)],
        new Dictionary<string, LidarrCatalogTrack[]>());
    var staleHtml = File.ReadAllText(Path.Combine(directory, PlaylistStatusReport.FileName));
    Equal(true, staleHtml.Contains("<tr data-status=\"pending\"><td>New</td><th scope=\"row\">Outage</th>"));
    Equal(true, staleHtml.Contains("Lookup failed · &lt;Bad &amp; Album&gt;"));
    outage = false;
    Equal(3, Run().Length);
    Equal(0, store.Read().Playlists["one"].Health!.LookupFailures);
}

static IEnumerable<ReportPlaylist> FailingReport(ReportPlaylist playlist)
{
    yield return playlist;
    throw new IOException("Simulated report write failure.");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}

static void Sequence<T>(T[] expected, IEnumerable<T> actual)
{
    if (!expected.SequenceEqual(actual))
    {
        throw new InvalidOperationException($"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
    }
}

static void Throws<T>(Action run) where T : Exception
{
    try { run(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

sealed class FakeSpotify(PlaylistSnapshot snapshot) : IPlaylistSource
{
    public int PlaylistReads { get; private set; }
    public int AlbumReads { get; private set; }
    public bool Fail { get; set; }
    public PlaylistSnapshot Snapshot { get; set; } = snapshot;
    public Dictionary<string, PlaylistSnapshot> Playlists { get; } = new();
    public Dictionary<string, SpotifyAlbumPosition> Positions { get; } = new();
    public List<string> PositionReads { get; } = [];

    public PlaylistSnapshot ReadPlaylist(string id)
    {
        PlaylistReads++;
        return Fail ? throw new InvalidDataException("Source unavailable") : Playlists.GetValueOrDefault(id, Snapshot);
    }

    public string? ReadAlbum(string id)
    {
        AlbumReads++;
        return id == Snapshot.Tracks[0].Id ? "First Album" : null;
    }

    public SpotifyAlbumPosition? ReadAlbumPosition(string id)
    {
        PositionReads.Add(id);
        return Positions.GetValueOrDefault(id);
    }
}

sealed class FakeMusicBrainz(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<string> Requests { get; } = [];
    public List<long> RequestTimes { get; } = [];

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.Host != "musicbrainz.org" || uri.AbsolutePath != "/ws/2/url" || request.Headers.UserAgent.Count == 0)
        {
            throw new InvalidOperationException("Unexpected MusicBrainz request.");
        }

        var resource = uri.Query.Split('&')[0]["?resource=".Length..];
        var album = Uri.UnescapeDataString(resource);
        Requests.Add(album);
        RequestTimes.Add(Stopwatch.GetTimestamp());
        return respond(album);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));
}

sealed class FakeNavidrome : INavidrome
{
    public NavPlaylist? Playlist { get; private set; }
    public NavSong? Song { get; set; }
    public NavSong? Other { get; set; }
    public bool FailAfterCreate { get; set; }
    public bool FailMetadata { get; set; }
    public int Creates { get; private set; }
    public int Replacements { get; private set; }
    public Func<string, NavSong[]>? SearchHandler { get; init; }
    public NavAlbum[] Albums { get; init; } = [];
    public Dictionary<string, NavSong[]> AlbumTracks { get; } = new();
    public List<string> AlbumSearches { get; } = [];
    public List<string> AlbumsOpened { get; } = [];

    public void Ping() { }
    public NavSong[] Search(string query) =>
        SearchHandler?.Invoke(query) ?? ((query.StartsWith("Someone ") ? Other : Song) is { } song ? [song] : []);
    public NavAlbum[] SearchAlbums(string query)
    {
        AlbumSearches.Add(query);
        return Albums;
    }

    public NavSong[] GetAlbumSongs(string id)
    {
        AlbumsOpened.Add(id);
        return AlbumTracks[id];
    }

    public NavSong? GetSong(string id) => new[] { Song, Other }.Concat(AlbumTracks.Values.SelectMany(songs => songs))
        .FirstOrDefault(song => song?.Id == id);
    public NavPlaylist? GetPlaylist(string id) => Playlist?.Id == id ? Playlist : null;
    public NavPlaylist[] GetPlaylists() => Playlist is null ? [] : [Playlist];

    public string CreatePlaylist(string name, IReadOnlyList<string> songs)
    {
        Creates++;
        Playlist = new NavPlaylist("playlist", name, null, "owner", false, songs.Select(id => GetSong(id)!).ToArray());
        if (FailAfterCreate)
        {
            FailAfterCreate = false;
            throw new HttpRequestException("Connection dropped after create");
        }

        return Playlist.Id;
    }

    public void ReplaceSongs(string id, IReadOnlyList<string> songs)
    {
        Replacements++;
        Playlist = Playlist! with { Entries = songs.Select(id => GetSong(id)!).ToArray() };
    }

    public void UpdateMetadata(string id, string name, string comment, bool isPublic)
    {
        if (FailMetadata)
        {
            throw new HttpRequestException("Navidrome metadata update failed");
        }

        Playlist = Playlist! with { Name = name, Comment = comment, Public = isPublic };
    }
}
