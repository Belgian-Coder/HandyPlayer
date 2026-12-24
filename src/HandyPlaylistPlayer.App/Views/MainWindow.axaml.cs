using Avalonia;
using Avalonia.Platform.Storage;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HandyPlaylistPlayer.App.ViewModels;
using HandyPlaylistPlayer.Core;
using HandyPlaylistPlayer.Core.Dispatching;
using HandyPlaylistPlayer.Core.Features.Settings.GetSetting;
using HandyPlaylistPlayer.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HandyPlaylistPlayer.App.Views;

public partial class MainWindow : Window
{
    private KeybindingMap _keybindings = new();
    private readonly HashSet<Key> _heldKeys = [];

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => _heldKeys.Remove(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => _heldKeys.Clear(); // let go in another window
        // Also after a list that takes its own drags said no: it knows nothing of files.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnFileDrop, handledEventsToo: true);
        _ = LoadKeybindingsAsync();
    }

    private static List<(string Path, bool IsFolder)> DroppedFiles(DragEventArgs e) =>
        (e.DataTransfer.TryGetFiles() ?? []).Select(f => (Path: f.TryGetLocalPath(), IsFolder: f is IStorageFolder))
            .Where(f => f.Path != null && MainViewModel.CanDrop(f.Path, f.IsFolder))
            .Select(f => (f.Path!, f.IsFolder)).ToList();

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects = DroppedFiles(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFileDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File) || DataContext is not MainViewModel vm) return;
        e.Handled = true;
        if (OwnedWindows.Count > 0) return; // a question is open: nothing starts behind it
        var files = DroppedFiles(e);
        if (files.Count > 0) await vm.OpenDroppedAsync(files);
    }

    private async Task LoadKeybindingsAsync()
    {
        try
        {
            var dispatcher = App.Services.GetService<IDispatcher>();
            if (dispatcher == null) return;
            var json = await dispatcher.QueryAsync(new GetSettingQuery(SettingKeys.Keybindings));
            if (!string.IsNullOrEmpty(json))
                ReloadKeybindings(KeybindingMap.FromJson(json));
        }
        catch { /* use defaults */ }
    }

    public void ReloadKeybindings(KeybindingMap map)
    {
        _keybindings = map;
        ShowKeys();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainViewModel vm) vm.LeaveFullscreen = () => SetFullscreen(vm, false);
        ShowKeys();
    }

    private void ShowKeys()
    {
        (DataContext as MainViewModel)?.ShowKeys(_keybindings);
        Resources["TipEmergencyStop"] = $"Emergency Stop ({KeybindingMap.KeyLabel(_keybindings.Escape)})";
        Resources["TipLoopStart"] = $"Loop: start here ({KeybindingMap.KeyLabel(_keybindings.SetLoopA)})";
        Resources["TipLoopEnd"] = $"Loop: end here ({KeybindingMap.KeyLabel(_keybindings.SetLoopB)})";
        Resources["TipLoopClear"] = $"Loop: remove ({KeybindingMap.KeyLabel(_keybindings.ClearLoop)})";
        Resources["TipScriptSettings"] = $"Script settings: range, offset, intensity ({KeybindingMap.KeyLabel(_keybindings.ToggleOverrides)})";
    }

    private WindowState _stateBeforeFullscreen;

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel mainVm) return;
        var withModifiers = e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        // A key that is held down arrives again and again. A combination is not counted: the system can take it
        // (Alt+Space) and keep its release, and the next press would be lost.
        var repeated = !withModifiers && !_heldKeys.Add(e.Key);
        // Enter held on a button would press it again and again: Play, Next.
        if (repeated && e.Key == Key.Enter && e.Source is Button and not RepeatButton)
        {
            e.Handled = true;
            return;
        }
        // Settings keybind capture owns the keyboard: global shortcuts must not intercept it. Only Emergency Stop
        // goes first while something moves; with nothing moving, Escape cancels the capture.
        if (mainVm.OverlayPage is SettingsViewModel { IsCapturingKey: true } settings)
        {
            if (!IsMoving(mainVm) || ActionOf(e.Key, mainVm) != nameof(KeybindingMap.Escape)) return;
            settings.CancelKeyCaptureCommand.Execute(null);
        }
        var player = mainVm.Player;
        if (mainVm.ShowShortcutHelp && e.Key == Key.Escape)
        {
            mainVm.ShowShortcutHelp = false;
            if (!IsMoving(mainVm))
            {
                e.Handled = true;
                return;
            }
        }
        var action = ActionOf(e.Key, mainVm);
        // Under the list of shortcuts the focus stays on a hidden control, often a Play button or the sidebar: the window
        // takes the key, so that it cannot press or move that one. Emergency Stop goes on below; Tab moves the focus.
        var combined = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        // The same on the player under another page: full screen and back can leave the focus there, on a button or slider.
        var covered = mainVm.OverlayPage != null && e.Source is Visual source && source.FindAncestorOfType<PlayerView>(includeSelf: true) != null;
        if ((mainVm.ShowShortcutHelp && e.Key != Key.Tab || covered && e.Key != Key.Tab)
            && action != nameof(KeybindingMap.Escape)
            && (!combined || e.Key is Key.Space or Key.Enter) // Alt+F4 still closes the window
            && !(e.Key is (Key.Space or Key.Enter) && IsStopButton(e.Source)))
        {
            e.Handled = true;
            if (combined) return;
            if (action == nameof(KeybindingMap.ShowHelp)) mainVm.ToggleShortcutHelpCommand.Execute(null);
            else if (action == nameof(KeybindingMap.Fullscreen)) { if (!repeated) SetFullscreen(mainVm, !mainVm.IsFullscreen); }
            else if (action == nameof(KeybindingMap.VolumeUp)) player.HandleVolumeUp();
            else if (action == nameof(KeybindingMap.VolumeDown)) player.HandleVolumeDown();
            else if (action == nameof(KeybindingMap.ToggleMute)) player.HandleToggleMute();
            else if (action == nameof(KeybindingMap.PlayPause) && IsAboutToMove(mainVm)) await player.PauseUnseenAsync();
            return;
        }
        if (action == null) return;
        // Ctrl, Alt and Meta combinations are not shortcuts. Emergency Stop always works, and so does a modifier key
        // that an earlier version saved as a shortcut of its own.
        if (action != nameof(KeybindingMap.Escape) && withModifiers) return;

        // On the other pages Space and Enter press the button that has the focus. On the player page the last clicked
        // button keeps the focus, and Space must play or pause.
        if (mainVm.OverlayPage != null && e.Source is Button && e.Key is (Key.Space or Key.Enter)
            && action != nameof(KeybindingMap.Escape)) return;

        // The button that stops the device must never start it: Space plays on this page.
        if (e.Key is (Key.Space or Key.Enter) && IsStopButton(e.Source)) return;

        // Space is the only key for a check box. After a click it keeps the focus, but then Space plays or pauses.
        if (e.Source is CheckBox box && e.Key == Key.Space && box.Classes.Contains(":focus-visible") && action != nameof(KeybindingMap.Escape)) return;

        // On the other pages nobody sees the video: a key must not start or move it, only pause it.
        if (mainVm.OverlayPage != null && (action is nameof(KeybindingMap.NextTrack) or nameof(KeybindingMap.PrevTrack)
                or nameof(KeybindingMap.SeekForward) or nameof(KeybindingMap.SeekBackward)
                or nameof(KeybindingMap.SetLoopA) or nameof(KeybindingMap.SetLoopB) or nameof(KeybindingMap.ClearLoop)
                or nameof(KeybindingMap.NudgePlus) or nameof(KeybindingMap.NudgeMinus) or nameof(KeybindingMap.ToggleOverrides)
            || (action == nameof(KeybindingMap.PlayPause) && !IsAboutToMove(mainVm)))) return;

        // Don't intercept keys when focus is in input controls or interactive widgets. A list, a slider and a closed
        // drop-down keep only the keys that they use themselves: after a click there the other shortcuts must work.
        // Emergency Stop is the exception: it must work wherever the focus is.
        var keeps = e.Source switch
        {
            TextBox or ComboBoxItem or MenuItem or Avalonia.Controls.ContextMenu or MenuFlyoutPresenter => true,
            ComboBox { IsDropDownOpen: true } => true,
            // Enter also opens the list, so after a click Space plays or pauses; after Tab it opens the list.
            ComboBox list => e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown or Key.Enter or Key.F4
                || (e.Key == Key.Space && list.Classes.Contains(":focus-visible")),
            Slider => e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown,
            ListBoxItem => IsListKey(e.Key, mainVm.OverlayPage == null),
            // The history of the statistics: the arrows move its selection. Space still pauses.
            Visual cell when cell.FindAncestorOfType<DataGrid>(includeSelf: true) != null => e.Key != Key.Space && IsListKey(e.Key, false),
            _ => false,
        };
        if (keeps)
        {
            if (action != nameof(KeybindingMap.Escape)) return;
            // Emergency Stop on a letter key must not fire while typing.
            if (e.Source is TextBox && e.Key != Key.Escape && !covered && !mainVm.ShowShortcutHelp) return; // typing
            // With nothing moving, Escape first closes an open list or menu, and it does nothing to a text.
            if (!IsMoving(mainVm) && e.Source is (ComboBoxItem or ComboBox { IsDropDownOpen: true } or MenuItem or Avalonia.Controls.ContextMenu or MenuFlyoutPresenter or TextBox)) return;
        }
        // On another page with nothing moving, it would only close the paused video, out of sight.
        if (e.Key == Key.Escape && action == nameof(KeybindingMap.Escape) && mainVm.OverlayPage != null && !mainVm.IsFullscreen && !IsMoving(mainVm)) return;

        // Held down, Play/Pause would toggle and Next would skip again and again.
        if (repeated && action is nameof(KeybindingMap.PlayPause) or nameof(KeybindingMap.NextTrack) or nameof(KeybindingMap.PrevTrack))
        {
            e.Handled = true;
            return;
        }

        try
        {
            switch (action)
            {
                case nameof(KeybindingMap.PlayPause):
                    e.Handled = true; // before the wait: the focused button must not get this key too
                    // Not a toggle where the video is not seen: it could play what stopped a moment ago.
                    if (mainVm.OverlayPage != null) await player.PauseUnseenAsync();
                    else await player.PlayPauseCommand.ExecuteAsync(null);
                    break;
                case nameof(KeybindingMap.Escape):
                    e.Handled = true;
                    if (mainVm.IsFullscreen)
                    {
                        var moving = IsMoving(mainVm); // before leaving
                        SetFullscreen(mainVm, false);
                        // Escape only leaves full screen, as everywhere. A key chosen for Emergency Stop also stops.
                        if (e.Key == Key.Escape || !moving) break;
                    }
                    await player.EmergencyStopActionCommand.ExecuteAsync(null);
                    break;
                case nameof(KeybindingMap.Fullscreen):
                    if (!repeated) SetFullscreen(mainVm, !mainVm.IsFullscreen); // held down, it switched again and again
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.SeekForward):
                    e.Handled = true;
                    await player.HandleSeekForward();
                    break;
                case nameof(KeybindingMap.SeekBackward):
                    e.Handled = true;
                    await player.HandleSeekBackward();
                    break;
                case nameof(KeybindingMap.NextTrack):
                    player.NextTrackCommand.Execute(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.PrevTrack):
                    player.PreviousTrackCommand.Execute(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.NudgePlus):
                    player.HandleNudgeOffsetPlus();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.NudgeMinus):
                    player.HandleNudgeOffsetMinus();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.ToggleOverrides):
                    player.ToggleOverridePanel();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.VolumeUp):
                    player.HandleVolumeUp();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.VolumeDown):
                    player.HandleVolumeDown();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.ToggleMute):
                    player.HandleToggleMute();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.ShowHelp):
                    mainVm.ToggleShortcutHelpCommand.Execute(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.SetLoopA):
                    player.SetLoopACommand.Execute(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.SetLoopB):
                    player.SetLoopBCommand.Execute(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.ClearLoop):
                    player.ClearLoopCommand.Execute(null);
                    e.Handled = true;
                    break;
            }
        }
        catch (Exception ex)
        {
            var logger = App.Services.GetService<ILogger<MainWindow>>();
            logger?.LogWarning(ex, "Keyboard shortcut error for key {Key}", e.Key);
        }
    }

    /// <summary>While something moves, Escape always stops it, also when the user chose another key for that.</summary>
    private string? ActionOf(Key key, MainViewModel vm) =>
        key == Key.Escape && IsMoving(vm) ? nameof(KeybindingMap.Escape) : _keybindings.GetAction(key.ToString());

    /// <summary>A question covers the sidebar, so it shows its own stop button while something moves.</summary>
    internal void OfferStop(Window question, Button stop)
    {
        if (DataContext is not MainViewModel vm || !IsMoving(vm)) return;
        stop.IsVisible = true;
        stop.Click += (_, _) =>
        {
            _ = vm.Player.EmergencyStopActionCommand.ExecuteAsync(null);
            question.Close(null); // stops, and does not do what was asked
        };
    }

    private static bool IsMoving(MainViewModel vm) =>
        vm.IsStartingAVideo || vm.Player.IsPlaying || vm.Player.IsOpeningVideoOrScript || vm.Player.IsDeviceMoving || vm.OverlayPage is SettingsViewModel { IsCalibrationRunning: true };

    /// <summary>A video that plays, or that is on its way: a pause key must hold that one back too.</summary>
    private static bool IsAboutToMove(MainViewModel vm) =>
        vm.Player.IsPlaying || vm.Player.IsOpeningVideoOrScript || vm.IsStartingAVideo;

    private static bool IsStopButton(object? source) => source is Button button
        && AutomationProperties.GetAutomationId(button)?.EndsWith("EmergencyStop", StringComparison.Ordinal) == true;

    private static bool IsListKey(Key key, bool onPlayerPage) => key switch
    {
        Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown => true,
        Key.Left or Key.Right or Key.Space or Key.Enter => !onPlayerPage, // the grid of the library, and selecting
        _ => false,
    };

    /// <summary>A question is a window of its own and gets the keys, but Emergency Stop must always work.</summary>
    internal void OnKeyInDialog(KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm || ActionOf(e.Key, vm) != nameof(KeybindingMap.Escape)) return;
        // Not while typing a name; and with nothing moving, Escape only closes the question.
        if (e.Key == Key.Escape ? !IsMoving(vm) : e.Source is TextBox) return;
        e.Handled = e.Key != Key.Escape; // Escape also closes the question; another key must not press its button
        _ = vm.Player.EmergencyStopActionCommand.ExecuteAsync(null);
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Left with a button or key of the system, for example the green button of macOS: show the sidebar again.
        if (change.Property != WindowStateProperty || _changesFullscreen || !LeftFullscreen()) return;
        // Not at once: on the way to fullscreen Linux and macOS can report another state for a moment.
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (LeftFullscreen()) ((MainViewModel)DataContext!).ToggleFullscreenCommand.Execute(null);
        }, TimeSpan.FromMilliseconds(500));
    }

    private bool LeftFullscreen() =>
        WindowState is WindowState.Normal or WindowState.Maximized && DataContext is MainViewModel { IsFullscreen: true };

    private bool _changesFullscreen;

    private void OnShortcutOverlayClick(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.ShowShortcutHelp = false;
    }

    public void SetFullscreen(MainViewModel vm, bool fullscreen)
    {
        if (vm.IsFullscreen == fullscreen) return;
        _changesFullscreen = true;
        try { ChangeFullscreen(vm, fullscreen); }
        finally { _changesFullscreen = false; }
    }

    private void ChangeFullscreen(MainViewModel vm, bool fullscreen)
    {
        if (fullscreen)
        {
            // On macOS the green button can already have made the window full screen
            _stateBeforeFullscreen = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState;
            WindowState = WindowState.FullScreen;
            vm.ToggleFullscreenCommand.Execute(null);
        }
        else
        {
            vm.ToggleFullscreenCommand.Execute(null);
            WindowState = _stateBeforeFullscreen;
        }
    }
}
