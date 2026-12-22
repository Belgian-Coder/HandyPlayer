# HandyPlayer 1.1.14

This patch keeps the data of videos whose drive is not connected, and makes the pause of the device
surer. It has no new dependencies.

## The library

- A scan no longer removes the videos of a drive that is not connected, with their pairs, history,
  saved places and playlists. This also works when the drive is a folder or a link inside the
  library folder, and when only a file such as .DS_Store or desktop.ini is left.
- A video whose file you deleted still leaves the library. When you emptied the whole library
  folder, remove that folder in Settings.
- A network folder or drive that was away is watched again when it is back. New videos stayed away
  until the next start.
- Names with accents are found in every spelling, also in playlists of other programs.

## The device

- Emergency Stop or Play just after a pause is never followed by the move down of that pause.
- On a slow network the device no longer stays up after a pause, a stop or the calibration.

## The app

- Picture settings below zero and the default offset are saved right in every language.
- "3 minutes ago" is right in every time zone.
