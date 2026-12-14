using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechRecognition;
using Windows.Media.SpeechSynthesis;
using WinRT.Interop;

namespace app_one;

public sealed partial class MainWindow : Window
{
    // ------------------------------------------------------------------ native interop

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern int SetClassLong(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int obj);

    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr rgn, bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreatePolygonRgn(POINT[] points, int count, int fillMode);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateEllipticRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dest, IntPtr a, IntPtr b, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(uint action, uint param, StringBuilder buffer, uint winIni);

    private const int RGN_DIFF = 4, RGN_OR = 2;
    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20, GCL_HBRBACKGROUND = -10, BLACK_BRUSH = 4;
    private const int WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000, WS_BORDER = 0x00800000;
    private const int WS_EX_TOOLWINDOW = 0x00000080, WS_EX_APPWINDOW = 0x00040000;
    private const int WS_EX_EDGES = 0x00000001 | 0x00000100 | 0x00000200 | 0x00020000;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const uint DWMWCP_DONOTROUND = 1;

    // ------------------------------------------------------------------ layout constants

    private const int CollapsedFlare = 8, ExpandedFlare = 40;  // outward flare on each top corner
    private const int TriggerRadius = 40;        // cursor this close to the collapsed window expands it
    private const int HoldRadius = 24;           // while expanded, cursor may stray this far before it collapses
    private const double SpringOmega = 26;       // spring stiffness: higher = faster (settles in ~0.35s), never overshoots
    private const double FadeInMs = 35, FadeOutMs = 60;   // expanded content fade

    private static AppSettings S => AppSettings.Current;

    private IntPtr _hwnd;
    private uint _noRound;
    private DisplayArea _screen = null!;
    private bool _wantExpanded;
    private double _progress;                    // 0 = collapsed, 1 = expanded (spring position)
    private double _velocity;                    // spring velocity
    private long _lastFrameTs = Stopwatch.GetTimestamp();
    private double _contentOpacity;              // fade of the expanded content
    private double _collapsedOpacity = 1;        // fade of the collapsed (now playing) content
    private int _lastW = -1, _lastH = -1;

    // ------------------------------------------------------------------ setup

    public MainWindow()
    {
        this.InitializeComponent();
        // Keep the expanded content clear of the flares, the glass ring and the rounded bottom corners.
        const double pad = 12;
        double side = ExpandedFlare + RingWidth + pad;
        ExpandedContent.Margin = new Thickness(side, pad, side, RingWidth + pad);


        // Let our black content fill the whole window, including where the title bar would be.
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);  // no frame, no title bar
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;     // user can't drag the edges to resize
            presenter.IsMaximizable = false;   // no maximize (e.g. Win+Up)
            presenter.IsMinimizable = false;
        }

        // Paint every system-drawn edge black: border, caption, square corners, dark mode.
        var hwnd = WindowNative.GetWindowHandle(this);
        uint black = 0x00000000;   // COLORREF 0x00BBGGRR
        uint noRound = DWMWCP_DONOTROUND;
        uint dark = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref black, sizeof(uint));
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref black, sizeof(uint));
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(uint));
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(uint));

        // Remove every native frame style and paint the window's own background black.
        SetWindowLong(hwnd, GWL_STYLE, GetWindowLong(hwnd, GWL_STYLE) & ~(WS_CAPTION | WS_THICKFRAME | WS_BORDER));
        // Tool-window style + no app-window style keeps it out of Alt+Tab and the taskbar.
        SetWindowLong(hwnd, GWL_EXSTYLE, (GetWindowLong(hwnd, GWL_EXSTYLE) & ~(WS_EX_EDGES | WS_EX_APPWINDOW)) | WS_EX_TOOLWINDOW);
        AppWindow.IsShownInSwitchers = false;
        SetClassLong(hwnd, GCL_HBRBACKGROUND, GetStockObject(BLACK_BRUSH));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0037);  // FRAMECHANGED | NOMOVE | NOSIZE | NOZORDER | NOACTIVATE

        _hwnd = hwnd;
        _noRound = noRound;
        _screen = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);

        ApplyCollapsedSizing();
        LayoutWindow();
        _ = InitMediaAsync();

        // Re-apply sizes as soon as the settings window saves.
        AppSettings.Changed += () => DispatcherQueue.TryEnqueue(() => { ApplyCollapsedSizing(); LayoutWindow(); });

        // Run once per rendered frame (vsync-aligned, unlike a timer): polls the cursor, which lets
        // the hover zone extend past the tiny collapsed window, and drives the animations.
        CompositionTarget.Rendering += (_, _) => Tick();
    }

    // ------------------------------------------------------------------ per-frame logic

    private void Tick()
    {
        // Decide the target from the cursor position (hysteresis: easy to trigger, harder to lose).
        if (GetCursorPos(out var pt))
        {
            int top = _screen.WorkArea.Y;
            int halfW = _wantExpanded ? S.ExpandedWidth / 2 + ExpandedFlare : S.CollapsedWidth / 2 + CollapsedFlare;
            int cx = IslandCenterX(_fullW / 2);
            int h = _wantExpanded ? S.ExpandedHeight : S.CollapsedHeight;
            int m = _wantExpanded ? HoldRadius : TriggerRadius;
            bool inside = pt.X >= cx - halfW - m && pt.X <= cx + halfW + m
                       && pt.Y <= top + h + m;
            bool wasExpanded = _wantExpanded;
            _wantExpanded = inside || _busy;   // stay open while listening / thinking
            if (_wantExpanded && !wasExpanded) _ = LoadWallpaperAsync();   // pick up a changed wallpaper
        }

        // Now-playing: refresh from Windows every ~0.7s, animate the marquee every tick.
        var now = Environment.TickCount64;
        long ts = Stopwatch.GetTimestamp();
        double dt = Math.Min(0.05, (ts - _lastFrameTs) / (double)Stopwatch.Frequency);   // real elapsed time
        _lastFrameTs = ts;
        if (_media.Ready && !_refreshingMedia && now - _lastMediaRefreshMs > 700)
        {
            _lastMediaRefreshMs = now;
            _ = RefreshMediaAsync();
        }
        UpdateMarquee(dt);
        if (_contentOpacity > 0) UpdateMusicCardProgress();

        // Critically damped spring toward the target: eases in and out, never overshoots, and
        // reverses smoothly if the cursor changes its mind halfway.
        double target = _wantExpanded ? 1 : 0;
        if (_progress != target || _velocity != 0)
        {
            int steps = Math.Max(1, (int)Math.Ceiling(dt / 0.004));
            double h = dt / steps;
            for (int i = 0; i < steps; i++)
            {
                double accel = SpringOmega * SpringOmega * (target - _progress) - 2 * SpringOmega * _velocity;
                _velocity += accel * h;
                _progress += _velocity * h;
            }
            if (_progress < 0) { _progress = 0; _velocity = 0; }
            if (_progress > 1) { _progress = 1; _velocity = 0; }
            if (Math.Abs(target - _progress) < 0.0004 && Math.Abs(_velocity) < 0.02)
            {
                _progress = target;   // settled: snap exactly onto the target
                _velocity = 0;
            }
            ApplyProgress(_progress);
        }

        // Content stays hidden while the window is resizing: it fades in quickly once the
        // window is fully open, and fades out fast as soon as it starts to close.
        bool showContent = _wantExpanded && _progress >= 0.9;   // start just before the spring settles
        double fadeStep = dt * 1000 / (showContent ? FadeInMs : FadeOutMs);
        double opacity = showContent ? Math.Min(1, _contentOpacity + fadeStep)
                                     : Math.Max(0, _contentOpacity - fadeStep);
        if (opacity != _contentOpacity)
        {
            _contentOpacity = opacity;
            ExpandedContent.Opacity = opacity;
            ExpandedContent.Visibility = opacity > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // Screen x of the island's centre: the chosen position along the top edge, kept fully on screen.
    private int IslandCenterX(int halfWidth)
    {
        var wa = _screen.WorkArea;
        double c = wa.X + S.HorizontalPosition * wa.Width;
        double min = wa.X + halfWidth, max = wa.X + wa.Width - halfWidth;
        return (int)Math.Round(min > max ? wa.X + wa.Width / 2.0 : Math.Clamp(c, min, max));
    }

    // The window itself never moves or resizes while animating (that made content slide around):
    // it is fixed at the expanded size, and only its visible shape changes (see ApplyProgress).
    private int _fullW, _fullH;

    private void LayoutWindow()
    {
        int collapsedW = S.CollapsedWidth + 2 * CollapsedFlare;
        int expandedW = S.ExpandedWidth + 2 * ExpandedFlare;
        _fullW = (Math.Max(collapsedW, expandedW) + 1) & ~1;   // even, so the shape stays exactly centred
        _fullH = Math.Max(S.CollapsedHeight, S.ExpandedHeight);

        int x = IslandCenterX(_fullW / 2) - _fullW / 2;
        int y = _screen.WorkArea.Y;
        AppWindow.MoveAndResize(new RectInt32(x, y, _fullW, _fullH));

        // The collapsed content lives in the top strip: proportional rows keep it DPI-independent.
        CollapsedRow.Height = new GridLength(S.CollapsedHeight, GridUnitType.Star);
        RestRow.Height = new GridLength(Math.Max(1, _fullH - S.CollapsedHeight), GridUnitType.Star);

        // The wallpaper is laid over the whole monitor and offset so it lines up with the real
        // wallpaper behind the window: the ring then looks like blurred glass over it.
        var outer = _screen.OuterBounds;
        WallpaperCanvas.Width = _fullW; WallpaperCanvas.Height = _fullH;
        WallpaperImage.Width = outer.Width; WallpaperImage.Height = outer.Height;
        Canvas.SetLeft(WallpaperImage, outer.X - x); Canvas.SetTop(WallpaperImage, outer.Y - y);
        WallpaperTint.Width = _fullW; WallpaperTint.Height = _fullH;
        _ = LoadWallpaperAsync();

        _lastW = -1;
        ApplyProgress(_progress);
    }

    private string _wallpaperPath = "";
    private DateTime _wallpaperStamp;

    // Loads the current desktop wallpaper as a tiny image: stretched back up it looks heavily blurred.
    private async Task LoadWallpaperAsync()
    {
        try
        {
            var buf = new StringBuilder(520);
            SystemParametersInfo(0x0073 /* SPI_GETDESKWALLPAPER */, (uint)buf.Capacity, buf, 0);
            var path = buf.ToString();
            if (!File.Exists(path))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                    @"Microsoft\Windows\Themes\TranscodedWallpaper");
            if (!File.Exists(path)) return;

            var stamp = File.GetLastWriteTimeUtc(path);
            if (path == _wallpaperPath && stamp == _wallpaperStamp) return;   // unchanged
            _wallpaperPath = path; _wallpaperStamp = stamp;

            using var file = File.OpenRead(path);
            var bitmap = new BitmapImage { DecodePixelWidth = _screen.OuterBounds.Width };   // full screen resolution: the exact wallpaper, no blur
            await bitmap.SetSourceAsync(file.AsRandomAccessStream());
            WallpaperImage.Source = bitmap;

            // Match how Windows fits the wallpaper to the screen (Fill is the default).
            var style = Convert.ToString(Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Control Panel\Desktop", "WallpaperStyle", "10"));
            WallpaperImage.Stretch = style switch
            {
                "2" => Stretch.Fill,           // stretch
                "6" => Stretch.Uniform,        // fit
                _ => Stretch.UniformToFill,    // fill, span, centre...
            };
        }
        catch { /* no wallpaper available: the ring just shows the dark window background */ }
    }

    // Shapes the visible part of the (fixed-size) window for animation progress t (0..1): it grows
    // down and to both sides from the centre, and the top flares and bottom corners grow with it.
    private void ApplyProgress(double t)
    {
        double e = t;   // the spring already eases
        int radius = (int)Math.Round(CollapsedFlare + (ExpandedFlare - CollapsedFlare) * e);  // flare grows too
        int body = (int)Math.Round(S.CollapsedWidth + (S.ExpandedWidth - S.CollapsedWidth) * e);
        int width = (body + 2 * radius) & ~1;            // even: same centre every frame
        int height = (int)Math.Round(S.CollapsedHeight + (S.ExpandedHeight - S.CollapsedHeight) * e);
        int bottomRadius = (int)Math.Round(8 + 24 * e);  // 8px collapsed -> 32px expanded

        _collapsedOpacity = Math.Clamp(1 - e * 3, 0, 1);  // now-playing text fades out as the window opens
        // The wallpaper ring only exists when expanded: collapsed, the window is solid black to the very edge.
        WallpaperBox.Opacity = e;
        WallpaperBox.Visibility = e > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCollapsedVisibility();
        radius = Math.Min(radius, height);               // shapes can't be taller than the window
        // Leave a straight stretch of side between the flare and the bottom corner so the outline joins up.
        bottomRadius = Math.Clamp(bottomRadius, 0, Math.Max(0, height - radius));

        if (width == _lastW && height == _lastH) return;
        _lastW = width; _lastH = height;

        int ox = (_fullW - width) / 2;                   // the shape is centred inside the fixed window
        UpdateInnerShape(ox, width, height, radius, bottomRadius, RingWidth * e);  // ring grows in as it expands

        // Trace the exact outline as a polygon, one point per pixel of arc length. GDI's rounded-rect
        // and ellipse regions are only approximations, and their curves look lumpy.
        var pts = new List<POINT>();
        void Arc(double cx, double cy, double rad, double from, double to)
        {
            int n = Math.Max(6, (int)Math.Ceiling(rad * Math.Abs(to - from)));
            for (int i = 0; i <= n; i++)
            {
                double a = from + (to - from) * i / n;
                pts.Add(new POINT { X = (int)Math.Round(cx + rad * Math.Cos(a)), Y = (int)Math.Round(cy + rad * Math.Sin(a)) });
            }
        }
        double pi = Math.PI;
        int right = ox + width;
        // Left flare: concave curve from the top edge down into the left side (circle centred outside the shape).
        Arc(ox, radius, radius, -pi / 2, 0);
        // Left side, bottom-left corner, bottom edge, bottom-right corner, right side.
        Arc(ox + radius + bottomRadius, height - bottomRadius, bottomRadius, pi, pi / 2);
        Arc(right - radius - bottomRadius, height - bottomRadius, bottomRadius, pi / 2, 0);
        // Right flare: from the right side up to the top edge.
        Arc(right, radius, radius, pi, 3 * pi / 2);
        var arr = pts.ToArray();
        var region = CreatePolygonRgn(arr, arr.Length, 2 /* WINDING */);
        SetWindowRgn(_hwnd, region, true);  // the system owns the region after this call

        // Re-apply (only when settled, it's wasted work every frame) so the system's own corner rounding stays off.
        if (t == 0 || t == 1) DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref _noRound, sizeof(uint));
    }

    private const double RingWidth = 10;  // thickness of the glass border when fully expanded, in pixels (0 when collapsed)

    // The black body: the window outline pulled in by RingWidth. The flare curves become larger
    // circles, the bottom corners get smaller radii, and the top stays flush with the screen edge (no ring along the top).
    private void UpdateInnerShape(int ox, int w, int h, int r, int br, double d)
    {
        double x0 = Math.Sqrt(d * d + 2 * r * d);   // where the inset flare curve meets the top edge (y = 0)
        double ibr = Math.Max(0, br - d);           // inset bottom corner radius
        double bottom = h - d;

        var fig = new PathFigure { StartPoint = new Point(ox + x0, 0), IsClosed = true };
        fig.Segments.Add(new ArcSegment { Point = new Point(ox + r + d, r), Size = new Size(r + d, r + d), SweepDirection = SweepDirection.Clockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(ox + r + d, bottom - ibr) });
        fig.Segments.Add(new ArcSegment { Point = new Point(ox + r + d + ibr, bottom), Size = new Size(ibr, ibr), SweepDirection = SweepDirection.Counterclockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(ox + w - r - d - ibr, bottom) });
        fig.Segments.Add(new ArcSegment { Point = new Point(ox + w - r - d, bottom - ibr), Size = new Size(ibr, ibr), SweepDirection = SweepDirection.Counterclockwise });
        fig.Segments.Add(new LineSegment { Point = new Point(ox + w - r - d, r) });
        fig.Segments.Add(new ArcSegment { Point = new Point(ox + w - x0, 0), Size = new Size(r + d, r + d), SweepDirection = SweepDirection.Clockwise });

        var geometry = new PathGeometry();
        geometry.Figures.Add(fig);
        InnerShape.Data = geometry;

        // The canvas is sized in physical pixels; the Viewbox in the XAML stretches it to the window,
        // so the shape fits exactly whatever the display scaling is.
        InnerCanvas.Width = _fullW;
        InnerCanvas.Height = _fullH;
    }

    // ------------------------------------------------------------------ now playing

    private readonly MediaMonitor _media = new();
    private MediaSnapshot? _snap;
    private bool _refreshingMedia;
    private long _lastMediaRefreshMs;
    private string _lastMediaKey = "";
    private string _marqueeText = "";
    private string _shownKey = "";
    private double _marqueeOffset;

    private static readonly string[] IdlePhrases =
    {
        "Nothing playing - the quiet is nice too",
        "Silence is golden - press play on something",
        "Waiting for a song - any song",
        "No music right now - the speakers are resting",
        "Queue something up - this box is bored",
        "Tuned to static - try Spotify or SoundCloud",
    };
    private static readonly SolidColorBrush PlaceholderBrush = new(Windows.UI.Color.FromArgb(255, 90, 90, 90));
    private bool _idle, _mediaChecked;
    private string _idleText = "";

    private const double MarqueeSpeed = 18;   // pixels per second: slow
    private const double MarqueeGap = 48;     // empty space between the repeats of the text
    private const double EdgeFade = 18;       // matches the gradient width in the XAML

    private async Task InitMediaAsync() => await _media.InitAsync();

    private async Task RefreshMediaAsync()
    {
        _refreshingMedia = true;
        try
        {
            var snap = await _media.RefreshAsync();
            _snap = snap;

            UpdateMusicCardStatic(snap);
            PlayPauseIcon.Glyph = snap?.Playing == true ? "" : "";   // pause : play
            UpdateCollapsedVisibility();

            if (snap is not null && snap.Key != _lastMediaKey)
            {
                _lastMediaKey = snap.Key;
                _marqueeText = "";                 // restart the text from the beginning
                await UpdateCoverAsync(snap);
            }
            else if (snap is null)
            {
                _lastMediaKey = "";
                if (!_idle)
                {
                    // Nothing playing: gray placeholder cover and a random line of text.
                    _idle = true;
                    _idleText = IdlePhrases[Random.Shared.Next(IdlePhrases.Length)];
                    SetCovers(PlaceholderBrush);
                    _marqueeText = "";
                    _marqueeOffset = EdgeFade;
                }
            }
            if (snap is not null) _idle = false;
            _mediaChecked = true;
            UpdateCollapsedVisibility();
        }
        finally { _refreshingMedia = false; }
    }

    private async Task UpdateCoverAsync(MediaSnapshot snap)
    {
        try
        {
            SetCovers(CoverBrush);
            if (snap.Thumbnail is null) { SetCovers(PlaceholderBrush); return; }
            using var stream = await snap.Thumbnail.OpenReadAsync();
            var bitmap = new BitmapImage { DecodePixelWidth = 128 };   // small: no need to decode full art
            await bitmap.SetSourceAsync(stream);
            CoverBrush.ImageSource = bitmap;
            CardCoverBrush.ImageSource = bitmap;
        }
        catch { SetCovers(PlaceholderBrush); }
    }

    // The tiny collapsed cover and the expanded card cover always show the same thing.
    private void SetCovers(Brush brush)
    {
        CoverBorder.Background = brush;
        CardCover.Background = brush is ImageBrush ? CardCoverBrush : brush;
    }

    // Title / artist / button state of the expanded music card (changes only when the track does).
    private void UpdateMusicCardStatic(MediaSnapshot? snap)
    {
        CardTitle.Text = snap is null ? "Nothing playing" : (snap.Title.Length > 0 ? snap.Title : snap.Artist);
        CardArtist.Text = snap is null ? "Play something in Spotify or your browser" : snap.Artist;
        PrevButton.IsEnabled = PlayPauseButton.IsEnabled = NextButton.IsEnabled = snap is not null;
        if (snap is null) { CardProgress.Value = 0; CardPosition.Text = CardDuration.Text = "0:00"; }
    }

    // Progress bar and timestamps, refreshed every tick while the card is visible.
    private void UpdateMusicCardProgress()
    {
        if (_snap is null) return;
        var pos = _snap.Position;
        if (_snap.Playing) pos += DateTimeOffset.UtcNow - _snap.FetchedAt;
        if (_snap.Duration > TimeSpan.Zero && pos > _snap.Duration) pos = _snap.Duration;

        bool known = _snap.Duration > TimeSpan.Zero;
        CardProgress.Value = known ? pos.TotalSeconds / _snap.Duration.TotalSeconds : 0;
        CardPosition.Text = Fmt(pos);
        CardDuration.Text = known ? Fmt(_snap.Duration) : "--:--";
    }

    private void UpdateCollapsedVisibility()
    {
        CollapsedContent.Opacity = _collapsedOpacity;
        CollapsedContent.Visibility = _mediaChecked && _collapsedOpacity > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Sizes the cover, font and text box to fit the collapsed window height.
    private void ApplyCollapsedSizing()
    {
        double cover = Math.Clamp(S.CollapsedHeight * 0.4 + 3.2, 6, 26);
        double font = Math.Clamp(S.CollapsedHeight * 0.3 + 3.4, 6, 16);
        CoverBorder.Width = CoverBorder.Height = cover;
        MarqueeA.FontSize = MarqueeB.FontSize = font;
        MarqueeBox.Height = Math.Ceiling(font * 1.4);
        MarqueeBox.Width = Math.Max(60, Math.Min(240, S.CollapsedWidth - cover - 30));
        _marqueeText = "";
    }

    private void MarqueeBox_SizeChanged(object sender, SizeChangedEventArgs e) =>
        MarqueeBox.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };

    private static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private void UpdateMarquee(double dt)
    {
        if (!_mediaChecked || _collapsedOpacity <= 0) return;

        string text;
        if (_snap is null)
        {
            text = _idleText;
        }
        else
        {
            // "Artist - Song - 1:23/3:45" (time omitted when the app doesn't report a length).
            var pos = _snap.Position;
            if (_snap.Playing) pos += DateTimeOffset.UtcNow - _snap.FetchedAt;
            if (_snap.Duration > TimeSpan.Zero && pos > _snap.Duration) pos = _snap.Duration;

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(_snap.Artist)) parts.Add(_snap.Artist);
            if (!string.IsNullOrWhiteSpace(_snap.Title)) parts.Add(_snap.Title);
            if (_snap.Duration > TimeSpan.Zero) parts.Add($"{Fmt(pos)}/{Fmt(_snap.Duration)}");
            text = string.Join(" - ", parts);
        }

        if (text != _marqueeText)
        {
            _marqueeText = text;
            MarqueeA.Text = MarqueeB.Text = text;
            MarqueeA.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (_marqueeOffset == 0 || _lastMediaKey != _shownKey) _marqueeOffset = EdgeFade;
            _shownKey = _lastMediaKey;
        }

        double textW = MarqueeA.DesiredSize.Width;
        double boxW = MarqueeBox.Width;

        if (textW <= boxW)
        {
            // Fits: no need to scroll, just centre it.
            Canvas.SetLeft(MarqueeA, (boxW - textW) / 2);
            MarqueeB.Visibility = Visibility.Collapsed;
            return;
        }

        double unit = textW + MarqueeGap;
        _marqueeOffset -= MarqueeSpeed * dt;
        if (_marqueeOffset < EdgeFade - unit) _marqueeOffset += unit;   // seamless wrap
        MarqueeB.Visibility = Visibility.Visible;
        Canvas.SetLeft(MarqueeA, _marqueeOffset);
        Canvas.SetLeft(MarqueeB, _marqueeOffset + unit);
    }

    private async void PlayPauseButton_Click(object sender, RoutedEventArgs e) { await _media.TogglePlayPauseAsync(); _lastMediaRefreshMs = 0; }
    private async void NextButton_Click(object sender, RoutedEventArgs e) { await _media.NextAsync(); _lastMediaRefreshMs = 0; }
    private async void PrevButton_Click(object sender, RoutedEventArgs e) { await _media.PreviousAsync(); _lastMediaRefreshMs = 0; }

    // ------------------------------------------------------------------ voice assistant

    private readonly ClaudeAssistant _assistant = new();
    private readonly MediaPlayer _player = new();
    private SettingsWindow? _settingsWindow;
    private bool _busy;

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow();
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.Activate();
    }

    private async void MicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        MicButton.IsEnabled = false;
        try
        {
            if (string.IsNullOrWhiteSpace(S.ApiKey))
            {
                ResponseText.Text = "Add your API key first: click the gear icon, top right.";
                return;
            }

            ResponseText.Text = "Listening…";
            using var recognizer = new SpeechRecognizer();
            recognizer.Timeouts.InitialSilenceTimeout = TimeSpan.FromSeconds(6);
            recognizer.Timeouts.EndSilenceTimeout = TimeSpan.FromSeconds(1.2);
            var compiled = await recognizer.CompileConstraintsAsync();
            if (compiled.Status != SpeechRecognitionResultStatus.Success)
                throw new InvalidOperationException("Speech recognition isn't available: " + compiled.Status);

            var heard = await recognizer.RecognizeAsync();
            if (heard.Status != SpeechRecognitionResultStatus.Success || string.IsNullOrWhiteSpace(heard.Text))
            {
                ResponseText.Text = "Didn't catch that. Tap the mic and try again.";
                return;
            }

            ResponseText.Text = $"“{heard.Text}”\nThinking…";
            var reply = await _assistant.AskAsync(heard.Text);
            ResponseText.Text = reply;

            if (S.SpeakReplies)
            {
                var stream = await new SpeechSynthesizer().SynthesizeTextToStreamAsync(reply);
                _player.Source = MediaSource.CreateFromStream(stream, stream.ContentType);
                _player.Play();
            }
        }
        catch (Exception ex) when ((uint)ex.HResult == 0x80045509)
        {
            ResponseText.Text = "Turn on Settings > Privacy & security > Speech > Online speech recognition.";
        }
        catch (Exception ex) when ((uint)ex.HResult == 0x80070005)
        {
            ResponseText.Text = "Microphone blocked. Allow microphone access in Windows privacy settings.";
        }
        catch (Exception ex)
        {
            ResponseText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            MicButton.IsEnabled = true;
        }
    }
}
