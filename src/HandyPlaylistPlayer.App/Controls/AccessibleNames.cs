using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace HandyPlaylistPlayer.App.Controls;

/// <summary>
/// Gives every button, box and slider without a text of its own a name for screen readers: its tooltip, or the label in
/// front of it. One rule for the whole app, so a new control needs nothing.
/// </summary>
public static class AccessibleNames
{
    private const int LevelsUp = 3; // a label stands beside the control, or beside the panel around it

    private static bool _isOn;

    public static void Initialize()
    {
        if (_isOn) return;
        _isOn = true;
        Control.LoadedEvent.AddClassHandler<Button>((control, _) => SetName(control));
        Control.LoadedEvent.AddClassHandler<Slider>((control, _) => SetName(control));
        Control.LoadedEvent.AddClassHandler<ComboBox>((control, _) => SetName(control));
        Control.LoadedEvent.AddClassHandler<TextBox>((control, _) => SetName(control));
        Control.LoadedEvent.AddClassHandler<NumericUpDown>((control, _) => SetName(control));
    }

    private static void SetName(Control control)
    {
        if (control.TemplatedParent != null || AutomationProperties.GetLabeledBy(control) != null
            || !string.IsNullOrWhiteSpace(AutomationProperties.GetName(control))) return;
        // Of a box with a value the peer can give the value as its name: that does not say what it is for.
        if (control is Button && !string.IsNullOrWhiteSpace(ControlAutomationPeer.CreatePeerForElement(control).GetName())) return;

        if (ToolTip.GetTip(control) is string)
            control.Bind(AutomationProperties.NameProperty, control.GetObservable(ToolTip.TipProperty, tip => tip as string)); // "Play" becomes "Pause"
        else if (control is TextBox { PlaceholderText: { Length: > 0 } hint })
            AutomationProperties.SetName(control, hint);
        else if (LabelBefore(control) is { } label)
            AutomationProperties.SetLabeledBy(control, label);
    }

    private static TextBlock? LabelBefore(Control control)
    {
        Visual child = control;
        for (var level = 0; level < LevelsUp && child.GetVisualParent() is { } parent; level++, child = parent)
        {
            if (parent is not Panel panel) continue;
            for (var i = panel.Children.IndexOf((Control)child) - 1; i >= 0; i--)
            {
                var label = panel.Children[i] as TextBlock ?? panel.Children[i].GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(IsLabel);
                if (label != null && IsLabel(label)) return label;
            }
        }
        return null;

        static bool IsLabel(TextBlock text) => text.TemplatedParent == null && text.Text is { } words && words.Any(char.IsLetter)
            && text.FindAncestorOfType<Button>() == null && text.FindAncestorOfType<ListBox>() == null; // that is the name of another control
    }
}
