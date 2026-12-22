# HandyPlayer 1.1.7

This patch makes connecting a device easier and handles a lost connection better. It
has no new dependencies.

## Connecting

- Connect without a saved key now opens the place where you enter it. You can connect
  from there with one click.
- When the connection to the device drops in HSSP mode (the device plays the whole
  script by itself), the app now reconnects and starts the device again at the right
  place.
- Play, pressed while the app is reconnecting, now also starts the device after the
  reconnect.

## Device safety

- Emergency Stop is now on every page, and the button is larger.
- Pause and Stop in HSSP mode now also send a stop while the connection is lost.
  Before, the device could continue its script.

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
