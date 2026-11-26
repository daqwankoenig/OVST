using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace PhotoSpike.Viewer;

internal enum DecodeMode { Downscaled, Full }

/// <summary>
/// Throwaway photo viewer used to measure Avalonia on real-size JPEGs. It deliberately keeps decoding, caching and
/// display in one small file so each can be measured separately (diagnose first; no framework switch on a hunch).
/// </summary>
internal sealed class ViewerWindow : Window
{
    private readonly SpikeOptions _opt;
    private readonly string[] _files;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Border _host = new() { ClipToBounds = true, Background = Brushes.Black };
    private readonly TextBlock _hud = new() { Foreground = Brushes.White, Margin = new Thickness(8), FontSize = 13 };
    private readonly LayoutTransformControl _layout = new();
    private readonly Dictionary<string, int> _orientations = new();
    private bool _applyOrientation = true;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _translate = new(0, 0);

    // LRU cache of decoded bitmaps, keyed by (file index, decode mode).
    private readonly LinkedList<(int Index, DecodeMode Mode)> _lru = new();
    private readonly Dictionary<(int, DecodeMode), Bitmap> _cache = new();
    private readonly Dictionary<(int, DecodeMode), Task<Bitmap>> _inFlight = new();

    private DecodeMode _mode = DecodeMode.Downscaled;
    private int _index;
    private int _showToken;
    private bool _dragging;
    private Point _dragStart;
    private Vector _dragOrigin;

    // measurements
    private readonly List<double> _decodeMs = [];
    private readonly List<double> _showMs = [];
    private readonly List<double> _frameMs = [];

    public ViewerWindow(SpikeOptions opt)
    {
        _opt = opt;
        _files = Directory.EnumerateFiles(opt.Folder, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

        Title = "OVST photo spike";
        Width = 1280; Height = 800;
        Focusable = true;

        // Orientation is applied with a layout transform (so a rotated photo still fits the window); zoom/pan sit on top.
        _layout.Child = _image;
        _layout.RenderTransform = new TransformGroup { Children = { _scale, _translate } };
        _host.Child = _layout;
        var root = new Grid();
        root.Children.Add(_host);
        root.Children.Add(new Border { Child = _hud, Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false });
        Content = root;

        KeyDown += OnKeyDown;
        _host.PointerWheelChanged += OnWheel;
        _host.PointerPressed += (_, e) => { _dragging = true; _dragStart = e.GetPosition(_host); _dragOrigin = new Vector(_translate.X, _translate.Y); e.Pointer.Capture(_host); };
        _host.PointerReleased += (_, e) => { _dragging = false; e.Pointer.Capture(null); };
        _host.PointerMoved += (_, e) =>
        {
            if (!_dragging) return;
            var d = e.GetPosition(_host) - _dragStart;
            _translate.X = _dragOrigin.X + d.X; _translate.Y = _dragOrigin.Y + d.Y;
        };

        Opened += async (_, _) =>
        {
            if (_files.Length == 0) { _hud.Text = "No .jpg files found in " + opt.Folder; return; }
            if (opt.Auto) await RunBenchmarkAsync(); else await ShowAsync(0);
        };
    }

    // ------------------------------------------------------------------ interactive viewing

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_files.Length == 0) return;
        switch (e.Key)
        {
            case Key.Right: _ = ShowAsync((_index + 1) % _files.Length); break;
            case Key.Left: _ = ShowAsync((_index - 1 + _files.Length) % _files.Length); break;
            case Key.D: _mode = _mode == DecodeMode.Downscaled ? DecodeMode.Full : DecodeMode.Downscaled; _ = ShowAsync(_index); break;
            case Key.O: _applyOrientation = !_applyOrientation; _ = ShowAsync(_index); break;
            case Key.D0: ResetView(); break;
            case Key.Escape: Close(); break;
        }
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        var factor = Math.Pow(1.15, e.Delta.Y);
        var s = Math.Clamp(_scale.ScaleX * factor, 1.0, 16.0);
        _scale.ScaleX = s; _scale.ScaleY = s;
    }

    private void ResetView() { _scale.ScaleX = _scale.ScaleY = 1; _translate.X = _translate.Y = 0; }

    /// <summary>Shows photo i and returns once it is on screen. Time-to-display is what an inspector feels when flipping.</summary>
    private async Task ShowAsync(int i)
    {
        var token = ++_showToken;
        var sw = Stopwatch.StartNew();
        var bmp = await GetBitmapAsync(i);
        if (token != _showToken) return; // a newer flip superseded this one
        _index = i;
        ResetView();
        _image.Source = bmp;
        _layout.LayoutTransform = _applyOrientation ? OrientationTransform(OrientationOf(i)) : null;
        sw.Stop();
        _showMs.Add(sw.Elapsed.TotalMilliseconds);
        UpdateHud(bmp, sw.Elapsed.TotalMilliseconds);

        // Prefetch neighbours so the next flip can be instant.
        _ = GetBitmapAsync((i + 1) % _files.Length);
        _ = GetBitmapAsync((i - 1 + _files.Length) % _files.Length);
    }

    private Task<Bitmap> GetBitmapAsync(int i)
    {
        var key = (i, _mode);
        if (_cache.TryGetValue(key, out var hit)) { Touch(key); return Task.FromResult(hit); }
        if (_inFlight.TryGetValue(key, out var running)) return running;

        var mode = _mode;
        var task = DecodeAndStoreAsync(i, key, mode);
        _inFlight[key] = task;
        return task;
    }

    private async Task<Bitmap> DecodeAndStoreAsync(int i, (int, DecodeMode) key, DecodeMode mode)
    {
        var path = _files[i];
        var width = _opt.Width;
        var (bmp, ms) = await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            using var stream = File.OpenRead(path);
            var b = mode == DecodeMode.Full
                ? new Bitmap(stream)
                : Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.HighQuality);
            return (b, sw.Elapsed.TotalMilliseconds);
        });
        _decodeMs.Add(ms);
        _inFlight.Remove(key);
        _cache[key] = bmp;
        Touch(key);
        Evict();
        return bmp;
    }

    private void Touch((int, DecodeMode) key)
    {
        _lru.Remove(key);
        _lru.AddFirst(key);
    }

    private void Evict()
    {
        while (_lru.Count > _opt.CacheSize)
        {
            var oldest = _lru.Last!.Value;
            _lru.RemoveLast();
            if (_cache.Remove(oldest, out var b) && !ReferenceEquals(b, _image.Source)) b.Dispose();
        }
    }

    private void ClearCache()
    {
        _image.Source = null;
        foreach (var b in _cache.Values) b.Dispose();
        _cache.Clear(); _lru.Clear();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    }

    private void UpdateHud(Bitmap bmp, double showMs) =>
        _hud.Text = $"{Path.GetFileName(_files[_index])}  ({_index + 1}/{_files.Length})\n" +
                    $"EXIF orientation tag {OrientationOf(_index)}  applied: {(_applyOrientation ? "YES" : "NO")} (O to toggle)\n" +
                    $"mode {_mode}  decoded {bmp.PixelSize.Width}x{bmp.PixelSize.Height}  shown in {showMs:F0} ms\n" +
                    $"working set {Mb(Process.GetCurrentProcess().WorkingSet64)} MB   cache {_cache.Count}/{_opt.CacheSize}\n" +
                    "Left/Right flip, wheel zoom, drag pan, D toggle decode, 0 reset, Esc quit";

    // ------------------------------------------------------------------ EXIF orientation (spike-level reader)

    private int OrientationOf(int i)
    {
        var path = _files[i];
        if (!_orientations.TryGetValue(path, out var o)) _orientations[path] = o = ReadOrientation(path);
        return o;
    }

    /// <summary>Reads only the EXIF Orientation tag (1..8) from the start of a JPEG; 1 when absent. The file is never modified.</summary>
    private static int ReadOrientation(string path)
    {
        try
        {
            var buf = new byte[65536];
            int n;
            using (var f = File.OpenRead(path)) n = f.Read(buf, 0, buf.Length);
            var pos = 2;
            while (pos + 4 < n && buf[pos] == 0xFF)
            {
                var marker = buf[pos + 1];
                var len = (buf[pos + 2] << 8) | buf[pos + 3];
                if (marker == 0xE1 && pos + 10 < n && buf[pos + 4] == 'E' && buf[pos + 5] == 'x' && buf[pos + 6] == 'i' && buf[pos + 7] == 'f')
                {
                    var t = pos + 10; // start of the TIFF block
                    var big = buf[t] == 'M';
                    int U16(int at) => big ? (buf[at] << 8) | buf[at + 1] : buf[at] | (buf[at + 1] << 8);
                    int U32(int at) => big ? (buf[at] << 24) | (buf[at + 1] << 16) | (buf[at + 2] << 8) | buf[at + 3]
                                           : buf[at] | (buf[at + 1] << 8) | (buf[at + 2] << 16) | (buf[at + 3] << 24);
                    var ifd = t + U32(t + 4);
                    var count = U16(ifd);
                    for (var e = 0; e < count; e++)
                    {
                        var entry = ifd + 2 + e * 12;
                        if (entry + 12 > n) break;
                        if (U16(entry) == 0x0112) { var v = U16(entry + 8); return v is >= 1 and <= 8 ? v : 1; }
                    }
                    return 1;
                }
                pos += 2 + len;
            }
        }
        catch (Exception ex) when (ex is IOException or IndexOutOfRangeException) { /* unreadable header: treat as upright */ }
        return 1;
    }

    /// <summary>The transform that turns the stored pixels into the upright picture for each EXIF Orientation value.</summary>
    private static Transform? OrientationTransform(int o) => o switch
    {
        2 => new ScaleTransform(-1, 1),
        3 => new RotateTransform(180),
        4 => new ScaleTransform(1, -1),
        5 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(-1, 1) } },
        6 => new RotateTransform(90),
        7 => new TransformGroup { Children = { new RotateTransform(270), new ScaleTransform(-1, 1) } },
        8 => new RotateTransform(270),
        _ => null,
    };

    private static long Mb(long bytes) => bytes / (1024 * 1024);

    // ------------------------------------------------------------------ unattended benchmark

    private async Task RunBenchmarkAsync()
    {
        var report = new StringBuilder();
        void Line(string s) { Console.WriteLine(s); report.AppendLine(s); }

        Line($"OVST photo spike  {DateTime.Now:yyyy-MM-dd HH:mm}");
        Line($"Photos: {_files.Length} in {_opt.Folder}");
        Line($"Machine: {Environment.ProcessorCount} logical cores, .NET {Environment.Version}, decode width {_opt.Width}, cache {_opt.CacheSize}");
        Line("");

        foreach (var mode in new[] { DecodeMode.Downscaled, DecodeMode.Full })
        {
            _mode = mode;
            foreach (var (label, delayMs) in new[] { ("paced flip (400 ms per photo)", 400), ("rapid flip (60 ms per photo)", 60) })
            {
                ClearCache();
                _decodeMs.Clear(); _showMs.Clear();
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < _files.Length; i++)
                {
                    await ShowAsync(i);
                    await Task.Delay(delayMs);
                }
                sw.Stop();
                Line($"[{mode}] {label}");
                Line($"   time to show a photo (ms):  {Summary(_showMs)}");
                Line($"   decode time (ms):           {Summary(_decodeMs)}");
                Line($"   working set now: {Mb(Process.GetCurrentProcess().WorkingSet64)} MB, managed heap {Mb(GC.GetTotalMemory(false))} MB");
                Line("");
            }

            // Zoom + pan smoothness on one photo for 4 seconds.
            await ShowAsync(0);
            _frameMs.Clear();
            await ZoomPanTestAsync(TimeSpan.FromSeconds(4));
            var slow = _frameMs.Count(f => f > 33.4);
            Line($"[{mode}] zoom + pan, 4 s: {_frameMs.Count} frames, frame time (ms): {Summary(_frameMs)}, frames slower than 30 fps: {slow} ({100.0 * slow / Math.Max(1, _frameMs.Count):F1}%)");
            Line("");
        }

        using var p = Process.GetCurrentProcess();
        p.Refresh();
        Line($"Peak working set for the whole run: {Mb(p.PeakWorkingSet64)} MB");
        Line("Note: this process alone; Windows and other apps use additional memory.");

        File.WriteAllText("PhotoSpike-results.txt", report.ToString());
        Console.WriteLine("Saved PhotoSpike-results.txt in the current folder.");
        Close();
    }

    private async Task ZoomPanTestAsync(TimeSpan duration)
    {
        var clock = Stopwatch.StartNew();
        var last = TimeSpan.Zero;
        while (clock.Elapsed < duration)
        {
            await NextFrameAsync();
            var t = clock.Elapsed;
            if (last != TimeSpan.Zero) _frameMs.Add((t - last).TotalMilliseconds);
            last = t;
            var phase = t.TotalSeconds * 2 * Math.PI / 2.0;           // 2 s per cycle
            var s = 1 + 4.5 * (0.5 - 0.5 * Math.Cos(phase));          // 1x .. 5.5x
            _scale.ScaleX = _scale.ScaleY = s;
            _translate.X = 120 * Math.Sin(phase * 1.3);
            _translate.Y = 80 * Math.Cos(phase * 0.9);
        }
        ResetView();
    }

    private Task NextFrameAsync()
    {
        var tcs = new TaskCompletionSource();
        this.RequestAnimationFrame(_ => tcs.TrySetResult());
        return tcs.Task;
    }

    private static string Summary(List<double> v)
    {
        if (v.Count == 0) return "no samples";
        var s = v.Order().ToArray();
        double P(double q) => s[Math.Min(s.Length - 1, (int)Math.Ceiling(q * s.Length) - 1)];
        return $"avg {v.Average():F0}   median {P(0.5):F0}   95th pct {P(0.95):F0}   worst {s[^1]:F0}   (n={s.Length})";
    }
}
