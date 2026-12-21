# HandyPlayer 1.1.5

This patch fixes bugs in playback, device control, the library and settings.
It has no new dependencies.

## Playback and device

- The sync offset you save for a video and script pair is now used when that pair
  plays. Before, it was saved but not applied. A library rescan keeps it.
- An offset you set yourself is no longer overwritten by the automatic network
  delay correction. One video's offset no longer carries over to the next.
- Emergency Stop no longer sends a "return to bottom" movement afterwards. Only
  Pause does that.
- Patterns run on their own clock. They no longer start or move the loaded video.
- Disconnecting now also stops a running automatic reconnect.
- In HSSP mode (the script runs on the device), connecting now fails with an error
  when the clock sync with the server fails. Before, playback could run out of sync.
- In HSSP mode, a failed resync is tried again, and pause and play commands no
  longer interfere with each other.
- Resume works for videos whose length was not yet stored in the library.
- The volume slider and the actual volume match at startup.
- A finished video in a queue is no longer recorded twice in the history.

## Library and playlists

- Removing a library folder now asks for confirmation.
- Searching no longer deletes thumbnails of videos hidden by the search.
- Relocated files keep the right name, extension and library folder.
- The library notices changed files, and the missing-file count is refreshed.
- Playlist import finds videos by file name again.
- Dragging items in a filtered playlist moves the right item.
- Playback history shows local time.

## Settings

- Custom theme colors are kept when settings load.
- Pressing Escape while setting a shortcut cancels it and no longer triggers
  Emergency Stop.
- A changed auto-hide time for the player controls works immediately.
- "Clear Database Cache" now asks for confirmation. It also removes playlist entries
  and playback history that belong to the cleared files. Settings, library folders,
  playlist names and presets stay.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
