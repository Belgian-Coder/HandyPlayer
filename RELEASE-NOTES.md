# HandyPlayer 1.1.8

This patch makes large libraries fast, shows what is playing, and fixes the import of
settings and playlists. It has no new dependencies.

## Library

- The grid opens at once, also with thousands of videos. With 5,000 videos it took almost
  10 seconds, now about 0.1 second.
- The pictures of the grid no longer stay in memory after you leave the page.
- Searching and sorting are faster. After the list changes, the selected video stays
  selected and in view.
- The number of selected videos only counts the videos you see.
- A quick visit to another page no longer leaves empty pictures or an older list.

## Player and patterns

- The player shows the name of the video and of the script, or "No script".
- Open Script keeps the video where it is, and lets it play on. Before, it went back to
  the start and paused. Without a video, it now says what to do.
- The Patterns page shows whether the device is connected and has a Connect button.
- Emergency Stop, pressed right after Play All, now always wins.
- The help text of a page button in the menu no longer opens over the next button.

## Playlists and queue

- An imported M3U playlist keeps the order of the file. Relative paths and file://
  addresses now work, and videos with the same name in different folders are kept apart.
- Playing or restoring a long playlist starts faster.
- Save queue as playlist no longer fails when one video has left the library.
- The queue no longer keeps all its pictures in memory.

## Settings

- Import Data now reads the whole file first. A damaged file changes nothing. Before, it
  was imported halfway.
- Importing the same file twice no longer doubles your playlists and presets.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
