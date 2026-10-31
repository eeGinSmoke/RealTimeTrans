using System.Windows;
using System.Windows.Controls;
using Controls = System.Windows.Controls;
using Media = System.Windows.Media;
using RealTimeTrans.Models;

namespace RealTimeTrans.UI;

/// <summary>
/// Fills a panel with preset color swatches and a box for any other #RRGGBB value.
/// </summary>
public sealed class TextColorPicker
{
    private readonly List<(string Hex, Controls.RadioButton Swatch)> _swatches = new();
    private readonly Controls.TextBox _customBox;
    private bool _isSyncing;

    public string Value { get; private set; }

    public event Action? Changed;

    public TextColorPicker(WrapPanel panel, Style swatchStyle, string initial)
    {
        TextColor.TryNormalize(initial, out var value);
        Value = value;

        var group = panel.Name;
        foreach (var hex in TextColor.Presets)
        {
            var (r, g, b) = TextColor.ToRgb(hex);
            var swatch = new Controls.RadioButton
            {
                GroupName = group,
                Style = swatchStyle,
                ToolTip = hex,
                Content = new Border
                {
                    Width = 26,
                    Height = 26,
                    CornerRadius = new CornerRadius(4),
                    Background = new Media.SolidColorBrush(Media.Color.FromRgb(r, g, b)),
                    BorderBrush = new Media.SolidColorBrush(Media.Color.FromRgb(0xD1, 0xD5, 0xDB)),
                    BorderThickness = new Thickness(1),
                },
            };
            swatch.Checked += (_, _) => OnSwatchChecked(hex);
            _swatches.Add((hex, swatch));
            panel.Children.Add(swatch);
        }

        _customBox = new Controls.TextBox
        {
            Width = 84,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "自定义颜色，例如 #FFD54F",
        };
        _customBox.TextChanged += (_, _) => OnCustomTextChanged();
        _customBox.LostFocus += (_, _) => Sync(); // Drops anything that never became a valid color
        panel.Children.Add(_customBox);

        Sync();
    }

    private void OnSwatchChecked(string hex)
    {
        if (_isSyncing)
            return;

        Value = hex;
        Sync();
        Changed?.Invoke();
    }

    private void OnCustomTextChanged()
    {
        if (_isSyncing || !TextColor.TryNormalize(_customBox.Text, out var hex) || hex == Value)
            return;

        Value = hex;

        // Leave the box alone while typing, so the text isn't rewritten under the caret.
        _isSyncing = true;
        foreach (var (swatchHex, swatch) in _swatches)
            swatch.IsChecked = swatchHex == hex;
        _isSyncing = false;

        Changed?.Invoke();
    }

    private void Sync()
    {
        _isSyncing = true;
        foreach (var (hex, swatch) in _swatches)
            swatch.IsChecked = hex == Value;
        _customBox.Text = Value;
        _isSyncing = false;
    }
}
