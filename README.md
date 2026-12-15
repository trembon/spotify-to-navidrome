# Spotify to Navidrome

A Lidarr import list that reads public Spotify playlist pages, sends artists or albums to Lidarr, and mirrors the tracks already indexed by Navidrome. The plugin uses public Spotify HTML and the Navidrome Subsonic API. It needs no Spotify account or API key.

## Install

1. Use Lidarr **4.0.0.5236** with plugin support. The reference Docker package is `linuxserver/lidarr:nightly-4.0.0.5236-ls228` with .NET `10.0.15` and SQLite `3.53.4`. The reference Navidrome release is `0.64.2`.
2. In Lidarr, open **System → Plugins** and install `https://github.com/trembon/spotify-to-navidrome`. Lidarr downloads the `Lidarr.Plugin.SpotifyNavidrome.net10.0.zip` asset from [GitHub Releases](https://github.com/trembon/spotify-to-navidrome/releases).
3. After Lidarr restarts, open **Settings → Import Lists** and add **Spotify Playlist (Scraped)**. Enter a public playlist URL or 22-character Spotify playlist ID per tag, then enter the Navidrome base URL and the credentials for a dedicated playlist owner. Use a URL reachable from Lidarr, such as `http://navidrome:4533` on a shared Docker network. Include the base path if Navidrome is served under one.
4. Choose Lidarr's root folder, quality profile, metadata profile, and monitoring settings. Enable **Automatic Add** for scheduled refreshes. **Test** checks the first Spotify playlist and Navidrome authentication without creating playlists. Save and let the import-list task run, or trigger **Import List Sync** manually.

| Monitor mode | What the plugin sends to Lidarr |
| --- | --- |
| Entire Artist (default) | One entry per primary artist. Lidarr applies the metadata profile when monitoring the discography. |
| Specific Album | One entry per resolved artist and album. Tracks with unknown albums remain eligible for Navidrome matching and show a health warning. |
| None | One entry per primary artist. New artists are added unmonitored. |

**Add Featured Artists** adds guest credits in Entire Artist and None modes. Use another import-list instance when playlists need different Lidarr profiles or a different Navidrome destination. The plugin follows Lidarr's import-list schedule with a six-hour minimum between automatic runs.

Before submitting entries, the plugin checks exact local artist and album names, ignoring case and retaining punctuation. When needed it asks Lidarr's configured metadata provider and uses its first result, as Lidarr does. Album queries include the artist. A first result can still identify the wrong recording or artist, especially for similar names.

Lookups run sequentially within each list. Each distinct request gets one retry for temporary failures such as HTTP 500 or a timeout. Missing results and invalid IDs are skipped until the next refresh. Specific Album never falls back to adding an entire artist. Lidarr applies monitoring, profiles and exclusions when processing the resolved IDs. Errors during that later step can still fail a command.

## Playlists and troubleshooting

- If Lidarr exits during startup with `SpotifyNavidrome.Core` and `AssemblyLoadContext is unloading`, stop Lidarr and move `/config/plugins/trembon/spotify-to-navidrome` outside `/config/plugins`. Extract the v0.1.1 or later plugin ZIP into the original plugin path before starting Lidarr. Lidarr can delete saved import lists during startup if their plugin is missing.

- Synced playlists are public to Navidrome users by default and start with `[Spotify] `. Each playlist contains confident matches in Spotify order, including repeated tracks. Its comment links to Spotify and reports availability and the last successful sync time. Newly downloaded tracks can match after Navidrome indexes them and Lidarr refreshes the list.
- If an unmatched Spotify title ends in a named `(with …)` credit and Lidarr has a plausible imported copy, the plugin can verify the recording through the Spotify album's public MusicBrainz release link. This needs no API key. Each import-list refresh makes at most three MusicBrainz requests across its playlists. Album links are cached for 30 days and definitive misses for 7 days.
- **System → Status** shows Spotify read failures, Navidrome failures, unknown Spotify albums, unresolved Lidarr lookups, and missing tracks. Turn off **Warn About Missing Tracks** on a list to suppress its missing-track warning. Source failures and zero matches preserve any existing Navidrome tracks. Removing a source from the import list leaves its playlist in Navidrome.
- Spotify's public playlist embeds can stop at 100 entries. Enable **Allow first 100 tracks of large playlists** on an import list to use the first 100 positions in Spotify order for Lidarr, Navidrome, and the HTML report. The report and playlist comment show the limit and the full count when available. With the option off, an embed at the limit must match the full playlist count. Personalized mixes and playlists without a readable logged-out page are outside this release's scope. Spotify's published user guidelines prohibit scraping. [Spotify User Guidelines](https://www.spotify.com/se/legal/user-guidelines/)
- Preserve `/config/spotify-to-navidrome` with your Lidarr configuration. It contains the plugin's snapshots and Navidrome playlist IDs. The Navidrome password is stored in Lidarr's provider settings. Use HTTPS for connections outside a trusted local network.

## Playlist status report

In **Settings → Import Lists**, set **Report Output Folder** on each Spotify list you want to include. Use an absolute path that Lidarr can write to, such as `/reports` in Docker. A blank field disables export for that list. Lists using the same folder share one `playlist-status.html`, which the plugin refreshes after **Import List Sync** finishes.

This Docker Compose example gives the Lidarr service a dedicated report folder outside its config directory.

```yaml
volumes:
  - /srv/web/playlist-status:/reports
```

Set **Report Output Folder** to `/reports`. Open `/srv/web/playlist-status/playlist-status.html` on the host, or serve the folder through an existing web server. The file contains playlist and track names. Limit web access to the intended viewers.

Click a playlist heading to expand or collapse its tracks. A single playlist opens expanded. Reports with multiple playlists open collapsed. Track search and both status filters open playlists with matches and hide the rest. Clearing all filters restores the previous open and closed states.

The **Lidarr import** filter and column show the latest lookup for each requested artist or album. **Already in Lidarr** means an exact local match. **Resolved** means the plugin submitted IDs for Lidarr to process. Neither guarantees that a release is monitored. **Album unknown** means Spotify supplied no album title. **Artist not found** and **Album not found** indicate empty searches. **Lookup failed** indicates an error or unusable IDs. **Pending** includes snapshots saved before v0.1.9. The summary counts distinct unresolved requests and flags failures of a single list or a shared command. A shared failure does not identify which list caused it.

**Found in Navidrome** includes confident matches from other albums, singles, or compilations. When the last successful sync found no confident Navidrome match, the report distinguishes **File in Lidarr** from **Cataloged in Lidarr · No file imported**. **Artist in Lidarr · Track missing from Lidarr** means the primary artist is in Lidarr and the report found no matching track in its local catalog.

For tracks listed in Lidarr without a Navidrome match, **Lidarr album** shows one album initially and puts albums with an imported copy first. Use **Show more** to see additional albums. Set **Lidarr Web URL** on the Spotify import list to link to the album pages. Use the Lidarr address you open in your browser, including any reverse-proxy base path such as `https://music.example.com/lidarr`. Leave the setting blank to show album names as plain text.

The summary describes Navidrome separately from Lidarr. A playlist is **Pending** until a sync succeeds for its current Navidrome destination. A failed refresh displays the last successful sync results as **Stale**. After upgrading, run **Import List Sync** to populate the report.

## Build and test

The build uses the pinned LinuxServer image and the .NET 10 SDK. Lidarr's upstream revision for the image is `beafd022d5c7023576f00c7b45756d5d539b7a36`. The integration tests use Docker, Python 3, and OpenSSL. They generate silent audio and run with fresh Lidarr and Navidrome data.

```powershell
pwsh -File scripts/build.ps1
dotnet run --project tests/Core.Tests/SpotifyNavidrome.Tests.csproj -c Release
python tests/integration.py
python tests/integration.py --lidarr-5294
```

The ZIP is written to `.artifacts/`. Run `python tests/integration.py --from-github` to exercise Lidarr's repository install path against the published release.

## Release a new version

Bump `<Version>` in `src/Plugin/Lidarr.Plugin.SpotifyNavidrome.csproj` and push or merge to `main`. After the tests pass, GitHub Actions creates the `v<version>` tag and publishes the tested ZIP to GitHub Releases. `<MinimumLidarrVersion>` in the same project supplies the minimum version in the release notes. Rerun the failed jobs from the original workflow run if publishing is interrupted.
