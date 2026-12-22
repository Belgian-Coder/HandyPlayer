using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _ = LoadKeybindingsAsync();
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
        // Settings keybind capture owns the keyboard: global shortcuts must not intercept it
        // (Escape would trigger Emergency Stop instead of cancelling the capture).
        if (mainVm.OverlayPage is SettingsViewModel { IsCapturingKey: true }) return;
        var player = mainVm.Player;
        var action = _keybindings.GetAction(e.Key.ToString());
        if (action == null) return;
        // Ctrl, Alt and Meta combinations are not shortcuts. Emergency Stop always works, and so does a modifier key
        // that an earlier version saved as a shortcut of its own.
        if (action != nameof(KeybindingMap.Escape)
            && e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            return;

        // On the other pages Space and Enter press the button that has the focus. On the player page the last clicked
        // button keeps the focus, and Space must play or pause.
        if (mainVm.OverlayPage != null && e.Source is Button && e.Key is (Key.Space or Key.Enter)
            && action != nameof(KeybindingMap.Escape)) return;

        // Don't intercept keys when focus is in input controls or interactive widgets.
        // Space/Enter in a ListBox should select items, not toggle play/pause.
        // Emergency Stop is the exception: it must work wherever the focus is.
        if (e.Source is TextBox or Slider or ListBoxItem or ComboBox or ComboBoxItem)
        {
            if (action != nameof(KeybindingMap.Escape)) return;
            // Emergency Stop on a letter key must not fire while typing.
            if (e.Source is TextBox && e.Key != Key.Escape) return;
            // With nothing moving, Escape first closes an open list.
            var moving = player.IsPlaying || mainVm.OverlayPage is SettingsViewModel { IsCalibrationRunning: true };
            if (!moving && e.Source is (ComboBoxItem or ComboBox { IsDropDownOpen: true })) return;
        }

        try
        {
            switch (action)
            {
                case nameof(KeybindingMap.PlayPause):
                    await player.PlayPauseCommand.ExecuteAsync(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.Escape):
                    if (mainVm.IsFullscreen)
                        SetFullscreen(mainVm, false);
                    else
                        await player.EmergencyStopActionCommand.ExecuteAsync(null);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.Fullscreen):
                    SetFullscreen(mainVm, !mainVm.IsFullscreen);
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.SeekForward):
                    await player.HandleSeekForward();
                    e.Handled = true;
                    break;
                case nameof(KeybindingMap.SeekBackward):
                    await player.HandleSeekBackward();
                    e.Handled = true;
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

    private void OnShortcutOverlayClick(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.ShowShortcutHelp = false;
    }

    public void SetFullscreen(MainViewModel vm, bool fullscreen)
    {
        if (vm.IsFullscreen == fullscreen) return;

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
