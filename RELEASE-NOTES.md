# HandyPlayer 1.1.11

This patch makes the player easier to read, keeps the device and the video together, and
fixes the settings, playlist and player pages. It has no new dependencies.

## Easier to read

- The buttons "Script" and "Audio" are now called "Script settings" and "Audio & subtitles",
  and their panels use full words: "Speed limit", "Edging from", "Keep", "Delete".
- The sidebar, the key list and the tooltips show the keys that you chose in Settings, not
  only the standard keys.
- The buttons of the player stand on one line. A screen reader can name each of them.
- On the Patterns page, Connect is at the top, and "Speed" and "Stroke range" replace the
  technical terms.
- Settings show the answer to a click on every tab, for example after an import.
- Questions fit their window, name what they do ("Remove", "Clear" or "Delete"), and close
  with Escape.

## The device

- With HSSP the device stops while the video waits for data, for example on a slow network
  drive, and when a video breaks off. Before, it went on alone.
- After a seek the device starts at the exact place of the video.
- The Emergency Stop key also works while a question is open.
- A failed connection says what to do: check the key, switch the Handy on, wait, or try
  again later when the server is away.
- Escape sends the stop again when the Handy did not get the last one.
- Settings say when the firmware of the Handy needs an update.
- With HSSP, "Script settings" says that only the offset has an effect.
- During a seek the device stops at once and starts when the video is there. Before, it
  played on at the old place, and on a slow drive it could start too early.
- With a negative offset the device no longer starts too early at the beginning of a video.
- When the app ends by an error, it stops the device first.
- When the Handy was restarted or used by another app, the app sets the right mode again.
  Before, it said "Connected" while nothing moved.
- A lost last move, such as the one to the bottom at a pause, is sent again.
- More than 100% intensity stays inside the range that you chose.
- A very low speed limit no longer keeps the device at the bottom.
- The device stays in time after the computer slept or its clock was changed.
- Emergency Stop in the last moment of a video no longer lets the next video start.

## Videos and scripts

- A video that cannot be opened gives a message. One that hangs, for example on a network
  drive, no longer holds up the next video.
- Quick clicks on the seek buttons add up.
- Names such as "Scene_1080p_60fps" and "Video.mp4.funscript" find their own script. The
  script of a film no longer goes to its trailer or preview.
- Scripts in UTF-16, or with a number as their version, can be read.
- A script that you edit while it is next in the queue is read again.
- Many videos are marked as watched in one step.

## Queue, library and playlists

- After a click in the sidebar or the queue, all shortcuts still work.
- Shuffle plays every video of the queue once. Before, it skipped the ones that landed
  before the current video, and "Shuffle Play" played the whole playlist twice. Videos that
  you add while shuffle is on are mixed in too.
- The buttons for shuffle and repeat show which kind is on.
- A video that you start in the library is shown at once.
- Deleting a playlist asks first.
- A library folder that is empty because its drive is not connected keeps its videos, pairs,
  playlist entries and saved positions. Before, a scan removed them.
- A scan names the folders that it could not read. After many changes at once in a folder,
  such as a large copy, the library is read again completely.
- An empty queue says how to fill it.
- Adding or removing a folder in Settings keeps a connection key that you typed but did not
  save yet.
- Escape closes the list of shortcuts.
- Leaving fullscreen with a button of the system shows the sidebar again.

## Fixed

- Linux: the installer no longer removes itself when it is started from its own target
  folder, and two files whose names differ only in capitals keep their own data.
- After an import the chosen preset stays chosen. The GPU rendering API and the ICC color
  profile say that they change after a restart.
- Closing the app during a scan no longer loses the queue or the position.
- Calibration stops when you open another tab of Settings. Before, the device went on
  moving while its Stop button was out of sight.
- A shortcut that waits for a key stops waiting when you open another tab. Before, it took
  the next key that you typed, and Escape did not stop the device.
- The playlist that is open stays open when you come back to the page or rename it.
- A double click on a column header, a checkbox or the empty space no longer starts a video
  and replaces the queue.
- The seek bar follows the video again after another window took the mouse, and only the
  left mouse button seeks.
- In fullscreen the controls stay while you hold the seek bar or have a list open.
- "Remember playback position" also works for the video that is already open.
- Clearing the database cache waits for a scan that runs.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
