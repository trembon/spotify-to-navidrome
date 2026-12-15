# v0.1.9

- A failed artist or album search no longer stops other Spotify entries from reaching Lidarr. Temporary failures get one retry, and unresolved items are checked again on the next sync.
- All monitoring modes use Lidarr's internal metadata services. Specific Album still requests only the selected albums.
- The HTML report now separates Navidrome sync status, Lidarr lookups and failed import commands. Filter by import status to find skipped entries. System → Status also shows unresolved lookups.
- Existing settings and snapshots remain compatible. Older lookups show Pending until the next refresh. No additional credentials are needed.

Minimum Lidarr Version: 4.0.0.5236
