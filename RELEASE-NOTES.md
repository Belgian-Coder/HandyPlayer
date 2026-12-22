# HandyPlayer 1.1.6

This patch makes stopping the device more reliable and fixes bugs in playback, the
library, playlists and settings. It has no new dependencies.

## Device safety

- Emergency Stop now also ends a stroke that is already running. Before, the device
  could finish that stroke first.
- Pause and Stop always win. A play command that was still on its way can no longer
  start the device again afterwards.
- A stop command that gets lost on the network is sent again.
- Escape now works as Emergency Stop when a list, slider or text box has the focus.
- Emergency Stop, a lost connection or leaving Settings now ends the sync
  calibration. Before, the device kept moving.
- In HDSP mode (the app sends every movement), the app now notices when the Handy
  server answers "device not connected" and reconnects. Before, it kept sending
  commands that did nothing.
- A changed Handy protocol is used from the next connect. Before, changing it during
  playback could leave the device running after Pause.

## Playback

- Play works again after a video has ended and after Emergency Stop.
- A missing or damaged video shows an error at once, instead of an empty player.
- Pressing Next quickly plays only the last video you chose.
- Pressing Stop while a video loads no longer starts it afterwards.
- Resume uses the last position you reached. A position is no longer saved for the
  wrong video.
- Watch time counts only the time a video really played, without pauses.
- A pattern stops by itself when it has ended.

## Library and playlists

- Removing a missing file from the library no longer deletes the file from disk when
  it has come back.
- Deleting a video keeps its script when another video uses it, or when the video
  itself could not be deleted.
- "Set Script Offset" shows and saves the right value.
- Rescanning keeps your pairs when something goes wrong halfway.
- A folder without access no longer stops the scan of the other folders.
- Finding duplicates is more reliable for changed files.
- Opening a playlist quickly after another one shows the right videos.
- "Play Next" in the queue puts the video directly after the current one, also when it
  came earlier in the list. Videos longer than an hour show hours.

## Settings

- Importing settings now applies them at once, with all custom colors.
- Opening Settings no longer switches off the automatic sync offset. The offset 0 now
  clearly means "automatic".
- The app no longer writes a trace file during every playback.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
