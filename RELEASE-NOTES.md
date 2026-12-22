# HandyPlayer 1.1.9

This patch makes the script settings do what they say while the video streams to the
device, and makes the player easier to read and use in a small window. It has no new
dependencies.

## Player window

- All player buttons can now be reached in a small window with the queue open. The bar
  uses a second line when it needs one. Before, the script, picture and audio buttons and
  the volume fell off the edge.
- Text and icons on the accent color are now readable in every theme, and sliders follow
  the accent color.
- The main button and Emergency Stop keep their color when the mouse is on them. They
  turned gray.
- The buttons for the queue, script settings, picture and audio now have a name. The
  picture sliders show their full names.
- "Play Pattern" is only available when a device is connected, and says so.
- Space presses the button that has the focus on every page except the player.
- Leaving full screen goes back to a maximized window when it was maximized.
- The app no longer prepares four video decoders for pictures at every start, only when a
  picture is needed.

## Device motion and script settings

- The automatic offset now cancels the network delay. It had the wrong sign, so in
  streaming mode every move came later instead of earlier. If you corrected this by hand,
  check your offset once: your own offsets work as before. Presets also stored the
  automatic offset. If a preset now moves too late, choose the offset and save it again.
- A preset without an offset, and Reset, go back to the usual offset. They set it to 0 and
  switched the automatic offset off.
- With a speed limit, the device first goes down slowly after an emergency stop or a lost
  connection. Its first move ignored the limit, and so did the move down at a pause or stop.
- In streaming mode the device now follows the playback speed. At 2x its moves took twice
  as long as the video.
- The speed limit and edging now look at the move itself. They used the pause since the
  move before, so slow moves were cut and fast ones passed.
- A move of more than 5 seconds keeps the speed of the script. It arrived too early.
- Scripts marked as inverted now move the right way around, also on the heatmap.
- A preset now also saves its edging, and choosing a preset no longer leaves the edging of
  the one before switched on.
- The offset of a preset stays when the next video starts. An offset saved for the video
  itself still wins.
- The heatmap stands below the same time of the video, also when the script is shorter.
- Export and import keep the playlist of a preset. The list of playlists in Script settings
  is always up to date.
- Calibration now reacts to the offset buttons, and Settings explains the direction:
  higher means that the device moves earlier.
- With HSSP a new offset reaches the device after half a second. It took up to 10 seconds.
- The player says why the device does not move: could not connect, connection lost, or the
  script did not reach the device. The message disappears when it is solved.
- A script that the server no longer has is uploaded again. The device kept refusing it.

## Video and shortcuts

- Pitch correction, video sync, dithering and automatic subtitles keep your choice after a
  restart. Turning pitch correction off now works.
- The video starts once when the app opens. Loading the settings no longer reloads it or
  asks for a restart.
- Changing the maximum volume no longer changes how loud the video is.
- An A-B loop needs two different points, and it no longer jumps while the video is paused.
- Ctrl, Alt and Windows key combinations no longer trigger player shortcuts. Emergency Stop
  still works with them.
- The shortcut list shows every key, and a key that is already in use is refused with the
  reason.
- The MetalFX choice is gone. The video engine does not have it, so it never did anything.

## Library

- The length of every video is now saved. Sorting by duration, the total time of the queue,
  the length filters of smart playlists and Statistics never knew it. For an existing
  library this is filled in the background, the first time you open it.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
