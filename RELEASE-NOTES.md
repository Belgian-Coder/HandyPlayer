# HandyPlayer 1.1.13

This patch makes the movement of the device calmer after a jump. It has no new dependencies.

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
