# HandyPlayer 1.1.4

This patch refreshes the UI and logging dependencies:

- Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent, Avalonia.Fonts.Inter,
  Avalonia.Headless and Avalonia.Skia 12.2.0 -> 12.2.1.
- Serilog.Sinks.File 7.0.0 -> 8.0.0.
- The app and macOS bundle version metadata are synchronized at 1.1.4.

Avalonia 12.2.1 includes text and glyph allocation improvements. Serilog.Sinks.File
8.0.0 improves fatal-event flushing and avoids a periodic-flush disposal race.
No before/after application performance benchmark was run for this patch.

The .NET 11 SDK/runtime, runtime-async compilation and composite ReadyToRun
settings remain at their already-qualified project settings. Native AOT is not
enabled. Avalonia.Controls.DataGrid remains independently versioned at 12.1.2.

Packaging retains the locked native-media inputs, required Windows MSI gate and
macOS ad-hoc signature checks. Windows artifacts make no code-signing claim;
Developer ID signing and notarization are not implemented. The packaging tool
stays on WiX 6.0.2; WiX 7's Open Source Maintenance Fee EULA needs a separate
owner decision.

Build, validation and native acceptance status must come from receipts for this
exact version and source. Publication and installation follow the selected local
release request and its target-specific checks.
