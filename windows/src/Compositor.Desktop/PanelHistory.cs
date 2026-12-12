using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Compositor.Desktop;

/// <summary>Only the dialog's draft changes. A pointer gesture or a compound edit contributes one step.</summary>
internal sealed class PanelHistory<T>
{
    private readonly Func<T> _capture;
    private readonly Action<T> _restore;
    private readonly Func<T, T, bool> _same;
    private readonly List<T> _states = [];
    private int _index, _groups;
    private bool _dragging, _restoring;

    internal PanelHistory(Window panel, Func<T> capture, Action<T> restore, Func<T, T, bool> same)
    {
        _capture = capture; _restore = restore; _same = same;
        _states.Add(capture());
        panel.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.Source is not Control source || !source.GetSelfAndVisualAncestors().Any(c => c is Slider or ToneSlider)) return;
            _dragging = true;
        }, RoutingStrategies.Tunnel);
        panel.AddHandler(InputElement.PointerReleasedEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, true);
        panel.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, true);
        panel.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            var undo = e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control;
            var redo = e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control
                || e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift);
            if (!undo && !redo) return;
            if (e.Source is ValueBox box) box.Commit();
            Move(redo ? 1 : -1);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        Changed();
    }

    internal void Begin() => _groups++;
    internal void End() { _groups--; Changed(); }
    internal void Group(Action action)
    {
        Begin();
        try { action(); }
        finally { End(); }
    }

    internal void Changed()
    {
        if (_restoring || _dragging || _groups > 0) return;
        var next = _capture();
        if (_same(_states[_index], next)) { _states[_index] = next; return; }
        _states.RemoveRange(_index + 1, _states.Count - _index - 1);
        _states.Add(next);
        if (_states.Count > 101) _states.RemoveAt(0);
        _index = _states.Count - 1;
    }

    private void Move(int direction)
    {
        if (_dragging || _groups > 0 || _index + direction < 0 || _index + direction >= _states.Count) return;
        _restoring = true;
        try { _index += direction; _restore(_states[_index]); }
        finally { _restoring = false; }
    }
}

internal static class NumericSteps
{
    internal static double ForRange(double span) => span >= 10 ? 1 : span > 1 ? .1 : .01;

    internal static void StepField(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Up or Key.Down) ||
            e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift) || e.Source is not Control source ||
            source.GetSelfAndVisualAncestors().OfType<NumericUpDown>().FirstOrDefault() is not { IsReadOnly: false, AllowSpin: true } field ||
            field.Value is not { } value) return;
        var increment = field.Increment;
        if (increment == 1 && field.FormatString?.Contains('.') == true)
            increment = (decimal)ForRange((double)field.Maximum - (double)field.Minimum);
        var amount = increment * (e.KeyModifiers == KeyModifiers.Shift ? 10 : 1) * (e.Key == Key.Up ? 1 : -1);
        field.SetCurrentValue(NumericUpDown.ValueProperty, Math.Clamp(value + amount, field.Minimum, field.Maximum));
        if (source is TextBox box) box.SelectAll();
        e.Handled = true;
    }
}
