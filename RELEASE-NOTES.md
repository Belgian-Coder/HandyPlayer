# HandyPlayer 1.1.13

This patch makes the movement of the device calmer after a jump, and some screens clearer. It has
no new dependencies.

## The device (HDSP)

- The app now keeps track of where the device is. After a jump, a loop, a stall or another
  setting it goes back to the script in about half a second, instead of as fast as it can.
- An A-B loop or a step back inside one long stroke moves the device again. It stood still
  until the next stroke.
- Another range, intensity, "Invert" or video speed works at once, also in the middle of a
  long stroke.
- The speed limit counts from where the device really is. After a jump it could go much faster.
- After a command that got lost, a calibration or an emergency stop, the first move is slow.
- A jump past the end of the script also moves the device to where the script ends.
- Edging no longer goes back up to the script at the start of a long stroke.
- A pause waits for the last move to arrive before it sends the device down. On a slow network the
  device could stay up.
- When a video ends just as you stop it, the next one no longer starts.
- An emergency stop or a play just after a pause is never followed by the move down of that pause.

## The app

- A video in the library says "Script", "No script" or "Check script". It showed "100%" or
  "70%", and nobody could know what that was. The tooltip says how the script was found.
- The tabs of Settings fit on one line. The calibration page says what to look at, and when to
  use + or -.
- The explanations in Settings are larger, easier to read and in plain words.
- Checked boxes, switched-on buttons and the open tab have the accent colour too.
- Screen readers can name every button, slider and field.
- A drive that is not connected can leave a folder with only a file of the system, such as
  ".DS_Store". A scan no longer takes that for an emptied folder: the videos keep all their data.
  When you really emptied that folder, remove it from the library in Settings.
- Moving through a pattern no longer changes the saved place of the video.
- A pattern that you start while a video is still opening no longer jumps to the place of the video.
- A video that cannot be opened no longer shows the script and the tracks of the one before.
- Subtitles no longer go off and on again just after the start of a video.
- "Auto-load matching subtitle files" off really loads none.
- Page Up and Page Down scroll Settings and the other pages. They started another video, and
  with it the device.
- The + and - of the number pad can no longer get two jobs.
- Move Up and Move Down in a playlist work with a search too.
- "Date Added" is the day in your own time zone.
- A change of the computer clock can no longer spoil the timing of the device or hang the pictures
  of the library.
