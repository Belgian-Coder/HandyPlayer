# HandyPlayer 1.1.12

This patch keeps your changes during a scan, shows what the device keys and settings do, and makes
the library, the queue and the keyboard do what you expect. It has no new dependencies.

## The device

- + and - show the new offset, also in fullscreen. The calibration shows the offset that is
  really used, and has a button to go back to the automatic one.
- The two Range sliders can no longer cross. That turned the movement around.
- With HSSP, the script settings that have no effect are off. Settings explain in plain
  words who plays the script.
- Emergency Stop also works while the next video is still being opened, and while Settings waits
  for a new shortcut.
- An old preset with a crossed range moves the device as before, and now shows it as "Invert".
- "Reset" in the script settings no longer sends the offset 0 for a moment.
- Closing the app waits for every attempt to stop a device that still moves.
- A line in a script without a time or a position is left out. It sent the device all the way down.
- The preset of a playlist ends with that playlist. What you play next gets your
  own settings back.

## Playing

- A video that repeats starts at the beginning, also with "Remember playback position".
- Next goes to the next video when "Repeat this video" is on.
- A video in the queue uses the script and the offset that it has now, not those of the
  moment you added it.
- A video that was moved while it waited in the queue plays from its new place.
- After "Open Script" the offset is no longer saved to the script that you had before.

## Keyboard

- Enter plays the video that has the focus, in the library and in the queue. Space checks a
  video in the library.
- Enter also connects after you type the connection key, and saves the name of a playlist.
- Messages about a key are also visible above the video, and the list of keys is no longer behind it.
- Tab can no longer become a shortcut. That made every page unusable without a mouse.

## Library, queue and playlists

- Long messages in the library have their own lines and no longer push the buttons away.
- The chosen card in the grid has a coloured border, and every card has a box to check it.
- "Fix Missing" shows the full file name, asks before it removes a file from the library, and
  closes when nothing is missing.
- "Fix Missing" keeps a file that is there again. When you moved a file and scanned it, removing the
  old one keeps its position, script and playlists.
- Deleting a video that you opened with "Open Video" keeps a script that another video uses.
- The queue shows and sorts whole names: "Show.S01E01" was only "Show".
- Another playlist no longer shows the videos of the one before while it loads.
- A network folder that does not answer no longer holds up the other library folders.
- An M3U file with internet addresses or with "#" in a file name is read correctly.
- A library that a newer HandyPlayer used is not opened by an older one, so nothing is damaged.
- "Scan All" names the skipped files of every folder, and also the folders that were not there.
- "Set Script Offset" says so when the video has no script.
- The buttons for shuffle and repeat show clearly when they are on. An empty queue has a
  button to the library.
- The menu of the right mouse button acts on the video you clicked, also when the list is
  loaded again meanwhile.
- The grid shows which videos are checked, and a scan no longer clears the checks.
- An offset, a script that you chose, or a video that you removed during a scan stays so.
- Adding the same folder twice keeps one folder.
- "Relocate" asks for a script when a script is missing, and keeps the data when a scan has
  already found the moved file.
- Removing many videos from the queue or a playlist takes a moment instead of many seconds.
- An import that stops halfway says so.
