using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;

namespace app_one;

public sealed partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(480, 900));

        var s = AppSettings.Current;
        ApiKeyBox.Password = s.ApiKey;
        ModelBox.Text = s.Model;
        SpeakToggle.IsOn = s.SpeakReplies;
        CollapsedWidthBox.Value = s.CollapsedWidth;
        CollapsedHeightBox.Value = s.CollapsedHeight;
        ExpandedWidthBox.Value = s.ExpandedWidth;
        ExpandedHeightBox.Value = s.ExpandedHeight;

        // Simulated display, to scale with the real primary display.
        var screen = DisplayArea.Primary.OuterBounds;
        _screenW = screen.Width;
        _screenH = screen.Height;
        DisplayCanvas.Height = DisplayCanvas.Width * _screenH / _screenW;
        FakeTaskbar.Width = DisplayCanvas.Width;
        FakeTaskbar.Height = Math.Max(2, DisplayCanvas.Height * (screen.Height - DisplayArea.Primary.WorkArea.Height) / _screenH);
        Canvas.SetTop(FakeTaskbar, DisplayCanvas.Height - FakeTaskbar.Height);

        _frac = s.HorizontalPosition;
        Redraw();
    }

    // ---------------------------------------------------------------- island position preview

    private const int CollapsedFlare = 8, ExpandedFlare = 40;   // keep in step with MainWindow
    private double _frac, _screenW = 1, _screenH = 1;
    private bool _dragging;

    private double Num(NumberBox box, int fallback) => double.IsNaN(box.Value) ? fallback : box.Value;

    // Half of the island's widest (expanded) size, as a fraction of the screen width: how close to
    // an edge the centre may go while the expanded island still fits on screen.
    private double EdgeFraction() => Math.Min(0.5, (Num(ExpandedWidthBox, 600) / 2 + ExpandedFlare) / _screenW);

    private void Redraw()
    {
        if (DisplayCanvas.ActualWidth <= 0 && DisplayCanvas.Width <= 0) return;
        double scale = DisplayCanvas.Width / _screenW;
        double edge = EdgeFraction();
        _frac = Math.Clamp(_frac, edge, 1 - edge);
        double center = _frac * DisplayCanvas.Width;

        double collW = (Num(CollapsedWidthBox, 400) + 2 * CollapsedFlare) * scale;
        double collH = Math.Max(2, Num(CollapsedHeightBox, 30) * scale);
        double expW = (Num(ExpandedWidthBox, 600) + 2 * ExpandedFlare) * scale;
        double expH = Math.Max(2, Num(ExpandedHeightBox, 130) * scale);

        IslandPreview.Width = collW; IslandPreview.Height = collH;
        Canvas.SetLeft(IslandPreview, center - collW / 2); Canvas.SetTop(IslandPreview, 0);
        GhostPreview.Width = expW; GhostPreview.Height = expH;
        Canvas.SetLeft(GhostPreview, center - expW / 2); Canvas.SetTop(GhostPreview, 0);

        PositionText.Text = $"Horizontal position: {(int)Math.Round(_frac * 100)}% across the top edge";
    }

    private void SetFromPointer(PointerRoutedEventArgs e)
    {
        _frac = e.GetCurrentPoint(DisplayCanvas).Position.X / DisplayCanvas.Width;
        Redraw();
    }

    private void Display_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _dragging = true;
        DisplayCanvas.CapturePointer(e.Pointer);
        SetFromPointer(e);
    }

    private void Display_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragging) SetFromPointer(e);
    }

    private void Display_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        DisplayCanvas.ReleasePointerCaptures();
    }

    private void PresetLeft_Click(object sender, RoutedEventArgs e) { _frac = 0; Redraw(); }
    private void PresetCenter_Click(object sender, RoutedEventArgs e) { _frac = 0.5; Redraw(); }
    private void PresetRight_Click(object sender, RoutedEventArgs e) { _frac = 1; Redraw(); }
    private void Size_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => Redraw();

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var s = AppSettings.Current;
            s.ApiKey = ApiKeyBox.Password;
            s.Model = ModelBox.Text.Trim();
            s.SpeakReplies = SpeakToggle.IsOn;
            s.HorizontalPosition = _frac;
            if (!double.IsNaN(CollapsedWidthBox.Value)) s.CollapsedWidth = (int)CollapsedWidthBox.Value;
            if (!double.IsNaN(CollapsedHeightBox.Value)) s.CollapsedHeight = (int)CollapsedHeightBox.Value;
            if (!double.IsNaN(ExpandedWidthBox.Value)) s.ExpandedWidth = (int)ExpandedWidthBox.Value;
            if (!double.IsNaN(ExpandedHeightBox.Value)) s.ExpandedHeight = (int)ExpandedHeightBox.Value;
            s.Save();
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Couldn't save: " + ex.Message;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
