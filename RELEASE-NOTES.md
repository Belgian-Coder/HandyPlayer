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

## The app

- A video in the library says "Script", "No script" or "Check script". It showed "100%" or
  "70%", and nobody could know what that was. The tooltip says how the script was found.
- The tabs of Settings fit on one line. The calibration page says what to look at, and when to
  use + or -.
- Checked boxes, switched-on buttons and the open tab have the accent colour too.
- Screen readers can name every button, slider and field.
