# HandyPlayer 1.1.7

This patch makes connecting a device easier, handles a lost connection better, and stops
the device when you close the app. It has no new dependencies.

## Connecting

- Connect without a saved key now opens the place where you enter it. You can connect
  from there with one click.
- When the connection to the device drops in HSSP mode (the device plays the whole
  script by itself), the app now reconnects and starts the device again at the right
  place.
- Play, pressed while the app is reconnecting, now also starts the device after the
  reconnect.
- When the device refuses the script or the start, the app now tries again by itself for
  as long as the video plays.
- After five failed tries, the app now keeps trying to reconnect every 30 seconds. The
  Disconnect button ends that.
- The choice "Intiface" is now marked as not available yet. It never worked.

## Device safety

- Emergency Stop is now on every page, and the button is larger.
- Pause and Stop in HSSP mode now also send a stop while the connection is lost.
  Before, the device could continue its script. If the stop does not arrive, the app
  sends it again after it reconnects.
- When the device does not take a new script, it no longer plays the script of the
  previous video.
- When you disconnect, or enter another key, while the device cannot be reached, the app
  keeps sending the stop for up to 10 minutes. Emergency Stop now also works in that time.
- Closing the app now stops the device first, and waits up to 5 seconds for it. Before,
  the device could finish its movement or go on with its script.
- Opening a video without a script, or another key, now also stops a device that was
  still busy with the previous script.

## Starting and closing

- Closing the app now saves the position and the watch time of the open video.
- Restore the queue on startup no longer replaces a video that you opened yourself. The
  last video plays by itself only when it was playing when you closed the app.
- When the app cannot start, a window now says why and what to do. Before, nothing
  appeared.
- A second copy of the app with the same data is now refused, so two copies cannot
  overwrite each other's data.

## Screens

- Settings > Keys shows the labels on your keyboard, such as "+" and "?", and lists the
  three keys for loops.
- The short list of keys in the sidebar is easier to read.
- Settings > About shows the right version.

## Limits

- The Windows files are not code-signed. The macOS build is ad-hoc signed and not
  notarized.
- Build and test results must come from the receipts for this exact version and
  source. Playback with a physical device is a separate check.
