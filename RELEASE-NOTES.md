# HandyPlayer 1.1.11

This patch makes the player easier to read and fixes the settings, playlist and player
pages. It has no new dependencies.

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

## Fixed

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
