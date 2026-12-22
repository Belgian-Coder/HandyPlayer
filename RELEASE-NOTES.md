# HandyPlayer 1.1.10

This patch protects the data of your library when files are renamed, linked or on a drive
that is not connected, and fixes patterns, playlists and the queue. It has no new
dependencies.

## Library

- Deleting a video on a drive that is not connected no longer removes it from the library.
  Its pairing, history and playlists stay, and the app says why nothing was deleted.
- A file whose name only changed in upper or lower case keeps its data.
- A folder with a link to itself no longer makes a scan endless, and a file is no longer
  shown twice through a link. The data of a second entry moves to the one that stays.
- A library folder inside another one keeps its files when the outer one is removed.
- Files on a drive that is not connected are no longer listed as missing.
- New and removed folders are noticed while the app runs.
- "Show.01" and "Show.02" are no longer paired with each other. A new script that you
  choose for a video replaces the earlier choice.
- The app no longer waits for a network folder that is gone.

## Patterns and device

- A pattern lasts as long as you chose. Slow patterns stopped up to 8 seconds early.
- With HSSP a pattern runs at its own speed, not at the speed of the last video.
- Opening a video while a pattern starts no longer starts that video by itself.
- The seed is only shown for the Random pattern, and says when it is not a whole number.
- Stop and a pattern no longer erase the position where you left a video.
- After a lost connection with HSSP the app first gets the time of the server again.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
