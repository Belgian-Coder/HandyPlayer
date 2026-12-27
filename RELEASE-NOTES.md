# HandyPlayer 1.1.28

## New in 1.1.28

- A stop or emergency stop can no longer be followed by the first slow move of a stream that was just starting.
- The video of your last session no longer starts by itself when you have gone to another page while it loaded.
- A video you open right after the start is no longer replaced by the video of your last session.
- A paused pattern has a Resume button.
- The colour strip of a script says on hover what its colours mean.

Not tried on a real device.
# HandyPlayer 1.1.27

## New in 1.1.27

- Drop a video or script on the window to open it, or a folder to add it to the library. A script dropped with its video is used for it.
- When a video has a script and the Handy is not connected, the player says to press Connect.
- Right-click a library video and choose Show in Folder.
- The empty player and library screens say that you can drop a video or folder.
- Small fixes to what is shown and played while a video is loading.

Not tried on a real device.

# HandyPlayer 1.1.26

## New in 1.1.26

- Double-click a video under Recent Playback, or press Enter, to play it again.
- With Intiface/HDSP, Pause and Stop move the device down at once, also when the video player is slow.
- Choosing a script or saving an offset no longer freezes the window during a library scan.

Not tried on a real device.

# HandyPlayer 1.1.25

## New in 1.1.25

- Videos keep their saved place and history after name swaps and renames. This works only when no script file changed.
- A chosen script replaces the automatic one at once. A saved offset returns when its pair returns.
- A video such as Clip (2) of another length no longer gets the script of Clip.
- Pause and Stop no longer wait for a slow video player. With Intiface/HDSP the running stroke still finishes.
- Stop is no longer held up while the app saves during a scan. Settings says when a setting could not be saved.
- A message says why the Handy stays still after a restart or its mode button.
- Statistics no longer shows 0m when video lengths are not known yet.
- Counts say 1 item instead of 1 items. Playlist search is greyed out until you choose a playlist.

Not tried on a real device.

# HandyPlayer 1.1.24

## New in 1.1.24

- A scan keeps your saved place, watched marks, history, playlists, pairings and offsets when a file is gone. Such a file is listed under Fix Missing, and has its data again when it is back.
- Settings export and import now include the movement range, speed limit and other script settings.
- The arrow keys no longer change the hidden sliders of closed Script settings.
- In HSSP, connecting no longer resets the stroke range that is set on the Handy itself.
- In HSSP, Pause and Stop stop the device before the video player answers.
- A Play that fails after Emergency Stop leaves the device where it is.
- A slow drive no longer holds up the window while a script is read.
- A renamed video plays from its new place; a queue keeps its missing videos.
- Fixes for reordering playlists with missing videos, deleting files that were replaced, arrow keys in Statistics and Fix Missing on slow drives.

# HandyPlayer 1.1.23

Small fixes. No new dependencies.

## New in 1.1.23

- A held Fullscreen key switches once.

- A first Windows build on a clean PC downloads its video library again.
- After a click on the seek bar while paused, the time shows the new place.
- Files that change while the app looks through the folders at its start are no longer missed.
- Choosing the preset that is already shown applies it again.
- Play pressed right after Pause or Stop is no longer taken as one more Pause or Stop, and two quick speed changes no longer move the script ahead (HSSP).
- A new default offset no longer replaces the open video's own offset, and "Save to video" no longer fixes the automatic offset; saving 0 brings the usual one back at once.

# HandyPlayer 1.1.22

Small fixes. No new dependencies.

## New in 1.1.22

- A video that cannot be opened no longer shows the length of the one before.
- "Empty the Library" now removes everything or, after an error, nothing.
- Removing a library folder no longer blocks the window, so Emergency Stop keeps working.
- Play after a video could not be opened, such as with its drive away, opens it again with its script.
- "Delete from Disk" in the queue names the file that will be deleted.
- Space plays and pauses also after a click on a slider or a list, and a held key counts once.
- The warning that the Handy may still move now shows on every page, above Emergency Stop.
- A video that Open Video still looks for no longer replaces what you chose meanwhile, or starts after a stop.
- Escape now also stops the Handy while it is still on its way down after a pause (HSSP).
- In HDSP mode, an old move is no longer sent again after a seek or after the end of the video.
- The script of a removed video is no longer sent to the Handy at a later connect.
- When a video that was moved cannot be deleted, its script is no longer deleted either.
- Import Data keeps two playlists with the same name as two playlists.
- A video that a scan finds in a new place keeps its saved position and history while it is open.
- When the drive of the last video is not connected, a restored queue stays on that video.
- A seek near the end while paused no longer marks the video as watched.

# HandyPlayer 1.1.21

Small fixes. No new dependencies.

## New in 1.1.21

- Removing the open video from the queue, or clearing the queue, also takes its picture, time and tracks away.
- Saving an empty queue as a playlist says that it is empty.

# HandyPlayer 1.1.20

Small fixes. No new dependencies.

## New in 1.1.20

- Sync calibration moves within your chosen range.
- A warning also shows when a pause, stop or disconnect does not reach the Handy, not only after Emergency Stop.
- The volume is that of the last time.
- When the range and speed limit cannot be saved, the app says so.
- In full screen the controls no longer fade away while the mouse rests on them.
- A queued file that is not found is named when the next one starts.
- Opening another script shows the right audio and subtitle choice.
- Dropping a queue row where no line shows no longer moves it.

# HandyPlayer 1.1.19

Small fixes. No new dependencies.

## New in 1.1.19

- A video that is open when its old library folder is removed keeps saving its place, history and offset.
- A video with a number, such as "Scene (2)", gets the script with that number before one without.
- Relocate also works for a renamed file that a scan already found, and the queue follows it.
- A video named only by a number gets a script from another folder only when both are the only ones with that number.
- Statistics: the column that shows how long you watched is called "Time Watched".
- After the app starts, the restored queue does not play by itself when you pressed stop meanwhile or the video of
  last time is gone, and it does not replace a pattern.
- A saved offset stays when a scan no longer finds its pair by name.
- A queued video stays when you copy your library elsewhere and remove the old folder.
- When the saved range and speed limit cannot be read, the app says so, does not save over them and does not start the
  restored video by itself.
- Settings say that changing the theme resets your own colors, and on a Mac which video settings have no effect.

# HandyPlayer 1.1.18

Small follow-ups. No new dependencies.

## New in 1.1.18

- A video that you move and rename keeps its history, position and places in playlists also when you then
  remove its old folder.
- Connect on the Patterns page pauses a video that plays behind it.
- A pattern that ends because the connection is lost says so.
- A library sorted by length keeps the selected video while the lengths are being read.
- A scan of a library with videos no longer shows grey placeholder bars behind them.
- While the list of shortcuts is open, a key can pause the video but not start or move it.
- The offset and Script settings keys work only on Now Playing.
- Previous after a replay of the same video goes to the video before it.
- A step back after a stop keeps your place in the video.
- Emergency Stop also works while a pattern or another script is still being loaded.
- Save and Connect pauses a video that plays behind Settings.
- Pause also holds back a video that is still opening behind another page or the list of shortcuts.
- An Emergency Stop key of your own stops at the first press in full screen. Escape still only leaves full screen.

# HandyPlayer 1.1.17

Stopping the device is more certain. No new dependencies.

## New in 1.1.17

- A pattern ends when the connection to the device is lost, also for a moment. Before, the device could go on
  with it after you switched it off and on.
- Changing to another connection key stops the old device at once.
- A stop that could not arrive is tried again in two more cases.
- A video that you move and rename into a folder that you then add keeps its pair, history and places in
  playlists, as long as the old folder still holds other files.
- A question window has its own Emergency Stop button while something moves.
- Settings, Calibration: has a Connect button, and no longer says "Connect the device first" when you are
  connected. Connecting there pauses a video that plays.
- Resetting the shortcuts while one waits for a key no longer changes that shortcut with your next key.

# HandyPlayer 1.1.16

Renaming a video is now safe at any moment, and Settings says what it does in plain words. This version has
no new dependencies.

## New in 1.1.16

- A renamed video keeps its data, also when you close the app during the next scan.
- Settings: "Clear Database Cache" is now "Empty the Library". It always removed scripts, history and places
  in playlists; now it says so. Those videos also leave the queue, as after removing a library folder.
- Playlist files of older programs keep letters such as é and ü. When two videos fit equally well, the
  import takes neither of them.
- Another thumbnail size also counts for the videos that you already have.
- A paused pattern says so and can be stopped.
- A video that you drop above the first row of the queue or a playlist goes to the top.
- Playlists: double-click a video, or press Enter, to play from there. "+ Smart" shows what you can choose.
  An empty playlist says why it is empty, and a smart or folder playlist says what it holds.
- The library is shown as you left it: grid or list, the size of the pictures and the order.
- The app says so when The Handy refuses to start a script, and a full disk or a busy database no longer
  closes the app.
- The question before you delete a video says that its history and its places in playlists go too.
- The menu of the queue acts on the video you click on, also when you selected several.
- Removing a preset and resetting the shortcuts ask first.
- A pattern ends when you disconnect, or when the app gives up reconnecting. Before, it started again by
  itself at the next connection.
- Duplicates have "Show in Library", and the Script column names the script file when you point at it.
- Closing the app is up to 2 seconds faster.

# HandyPlayer 1.1.15

This version came out of a review of the whole app. A video keeps its data wherever its file goes, the
device stays still after an emergency stop, and a pattern goes back to your video. It has no new dependencies.

## The device

- After an emergency stop nothing moves the device until you press Play. Before, another video, a pause or
  a stop could still send it down.
- Escape always stops while something moves, also with another key for Emergency Stop. Fullscreen has a
  Stop button. Space on the Emergency Stop button no longer plays.
- On the other pages a key no longer starts a video that you do not see.
- The device pauses with the video when the computer goes to sleep.
- On a slow connection the device follows the video, and is not stopped and started again and again.
- A low speed limit no longer keeps the device down with a dense script.
- When a stop does not arrive, the app keeps warning you until it does.
- The range, the speed limit and the other script settings are there again after a restart.
- An offset that you changed by hand stays when the connection comes back.
- Emergency Stop or Play just after a pause is never followed by the move down of that pause.

## Patterns

- A pattern lies over your video: when it ends or you stop it, the video is there again at its place, with
  its script.

## The library

- A video keeps its pair, offset, history, saved place and playlists when you rename it, move it to another
  folder of the library, or remove one of two library folders that hold it.
- A scan no longer removes the videos of a drive that is not connected. This also works when the drive is a
  folder or a link inside the library folder, or when another drive has its letter now.
- Deleting only deletes what you chose: not a file that has the same name now, and not a script that
  belongs to another video. A deleted video also leaves the queue.
- A video whose file you deleted still leaves the library. When you emptied the whole library folder,
  remove that folder in Settings.
- Scripts are matched better: "Scene (1)" no longer gets the script of "Scene (2)".
- A network folder or drive that was away is watched again when it is back.
- Names with accents are found in every spelling, also in playlists of other programs.

## The app

- A drive that is pulled out is no longer the end of a video: its place stays, and the next one does not start.
- Open Video uses what the library knows: your script, offset and saved place.
- Play starts a queue that you filled in the library. Removing a paused video does not play the next one.
- The queue is there again after a crash, and a queue that you emptied does not come back.
- An import scans its new folders and also sets back settings to their standard values.
- Large libraries are quicker: marking, shuffling and playlists no longer stop the window.
- The screen of a Mac stays on during a video.
- The log no longer holds the internet addresses of your scripts.
- Picture settings below zero and the default offset are saved right in every language, and "3 minutes ago"
  is right in every time zone.
- Screen readers read messages and errors out.
