using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Globalization;

// The radio map, drawn by the app itself (no browser): OpenStreetMap tiles darkened on the fly, stations on top.

class MapDot
{
    public double X, Y;        // position on the world map, 0..1
    public int Pri;            // which type gets drawn on top
    public RbItem It;
}

static class Tiles
{
    const int MaxInMemory = 220;
    static readonly object gate = new object();
    static readonly Dictionary<string, BitmapSource> mem = new Dictionary<string, BitmapSource>();
    static readonly Queue<string> order = new Queue<string>();
    static readonly List<int[]> want = new List<int[]>();
    static readonly Dictionary<string, DateTime> busy = new Dictionary<string, DateTime>();
    static int workers;
    public static Action Arrived;
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.Id, "tiles");

    public static BitmapSource Peek(int z, int x, int y)
    {
        BitmapSource b;
        lock (gate) mem.TryGetValue(z + "/" + x + "/" + y, out b);
        return b;
    }

    public static BitmapSource Get(int z, int x, int y)
    {
        string key = z + "/" + x + "/" + y;
        lock (gate)
        {
            BitmapSource b;
            if (mem.TryGetValue(key, out b)) return b;
            DateTime when;
            if (busy.TryGetValue(key, out when) && DateTime.UtcNow < when) return null;
            busy[key] = DateTime.UtcNow.AddSeconds(30);
            want.Add(new int[] { z, x, y });
            if (want.Count > 60)
            {
                int[] old = want[0];
                want.RemoveAt(0);
                busy.Remove(old[0] + "/" + old[1] + "/" + old[2]);
            }
            if (workers < 2)
            {
                workers++;
                Thread t = new Thread(Work);
                t.IsBackground = true;
                t.Start();
            }
        }
        return null;
    }

    public static void Clear()
    {
        lock (gate) { mem.Clear(); order.Clear(); want.Clear(); busy.Clear(); }
    }

    static void Work()
    {
        while (true)
        {
            int[] j;
            lock (gate)
            {
                if (want.Count == 0) { workers--; return; }
                j = want[want.Count - 1];        // newest request first: it's what is on screen
                want.RemoveAt(want.Count - 1);
            }
            string key = j[0] + "/" + j[1] + "/" + j[2];
            try
            {
                BitmapSource b = Load(j[0], j[1], j[2]);
                lock (gate)
                {
                    mem[key] = b;
                    order.Enqueue(key);
                    busy.Remove(key);
                    while (order.Count > MaxInMemory) mem.Remove(order.Dequeue());
                }
                Action a = Arrived;
                if (a != null) a();
            }
            catch (Exception ex) { RadioApp.Log("map tile " + key + ": " + ex.Message); }
        }
    }

    static BitmapSource Load(int z, int x, int y)
    {
        string file = Path.Combine(Dir, z + "_" + x + "_" + y + ".png");
        byte[] data = null;
        if (File.Exists(file) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(file)).TotalDays < 14) data = File.ReadAllBytes(file);
        if (data == null)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://tile.openstreetmap.org/" + z + "/" + x + "/" + y + ".png");
                req.UserAgent = AppInfo.Id + "/1.0 (+https://github.com/jeremyglenn87/come-and-stream-it)";
                req.Timeout = 10000;
                req.ReadWriteTimeout = 10000;
                using (WebResponse resp = req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (MemoryStream ms = new MemoryStream())
                {
                    st.CopyTo(ms);
                    data = ms.ToArray();
                }
                try { Directory.CreateDirectory(Dir); File.WriteAllBytes(file, data); } catch { }
            }
            catch
            {
                if (!File.Exists(file)) throw;
                data = File.ReadAllBytes(file);
            }
        }
        return Darken(data);
    }

    // flips light and dark while keeping the colors' hue, then tones it down
    static BitmapSource Darken(byte[] data)
    {
        BitmapFrame f;
        using (MemoryStream ms = new MemoryStream(data))
            f = BitmapFrame.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        FormatConvertedBitmap c = new FormatConvertedBitmap(f, PixelFormats.Bgra32, null, 0);
        int w = c.PixelWidth, h = c.PixelHeight, stride = w * 4;
        byte[] p = new byte[stride * h];
        c.CopyPixels(p, stride, 0);
        for (int i = 0; i < p.Length; i += 4)
        {
            int b = p[i], g = p[i + 1], r = p[i + 2];
            int hi = Math.Max(r, Math.Max(g, b)), lo = Math.Min(r, Math.Min(g, b));
            int k = 255 - hi - lo;
            r += k; g += k; b += k;
            int gray = (r * 3 + g * 6 + b) / 10;
            p[i] = Tone(gray + (b - gray) * 35 / 100);
            p[i + 1] = Tone(gray + (g - gray) * 35 / 100);
            p[i + 2] = Tone(gray + (r - gray) * 35 / 100);
            p[i + 3] = 255;
        }
        BitmapSource res = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, p, stride);
        res.Freeze();
        return res;
    }

    static byte Tone(int v)
    {
        v = v * 765 / 1000 + 13;
        return (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
    }
}

class MapView : FrameworkElement
{
    public int Zoom = 4;
    double cx, cy;                       // centre, 0..1
    public List<MapDot> Dots = new List<MapDot>();
    public Func<string, bool> Shows;
    public event Action<List<RbItem>> Picked;
    public event Action ViewChanged;

    Point dragFrom, mouseAt;
    bool dragging, moved;
    string hover;

    static readonly Brush Back = Frozen("#10131A"), Ink = Frozen("#10131A"), Label = Frozen("#EDEFF4"), LabelBack = Frozen("#E61D212C");
    static readonly Dictionary<string, Brush> fills = new Dictionary<string, Brush>();

    static Brush Frozen(string hex)
    {
        SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    static Brush Fill(string kind)
    {
        Brush b;
        if (!fills.TryGetValue(kind, out b)) { b = Frozen(Kinds.Color(kind)); fills[kind] = b; }
        return b;
    }

    public MapView()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.Hand;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Go(39.5, -98.35, 4);
    }

    public static double Nx(double lon) { return (lon + 180) / 360; }

    public static double Ny(double lat)
    {
        double s = Math.Max(-0.9999, Math.Min(0.9999, Math.Sin(lat * Math.PI / 180)));
        return 0.5 - Math.Log((1 + s) / (1 - s)) / (4 * Math.PI);
    }

    public double CenterLat { get { return Math.Atan(Math.Sinh(Math.PI * (1 - 2 * cy))) * 180 / Math.PI; } }
    public double CenterLon { get { return cx * 360 - 180; } }

    double World { get { return 256.0 * (1 << Zoom); } }

    public void Go(double lat, double lon, int zoom)
    {
        Zoom = Math.Max(3, Math.Min(18, zoom));
        cx = Nx(lon);
        cy = Ny(lat);
        Changed();
    }

    public void ZoomBy(int steps, Point at)
    {
        int z = Math.Max(3, Math.Min(18, Zoom + steps));
        if (z == Zoom) return;
        double dx = at.X - ActualWidth / 2, dy = at.Y - ActualHeight / 2;
        double wx = cx + dx / World, wy = cy + dy / World;
        Zoom = z;
        cx = Wrap(wx - dx / World);
        cy = Clamp(wy - dy / World);
        Changed();
    }

    public void ZoomBy(int steps) { ZoomBy(steps, new Point(ActualWidth / 2, ActualHeight / 2)); }

    static double Wrap(double x) { return x - Math.Floor(x); }
    static double Clamp(double y) { return Math.Max(0, Math.Min(1, y)); }

    void Changed()
    {
        hover = null;
        InvalidateVisual();
        Action a = ViewChanged;
        if (a != null) a();
    }

    Point ScreenOf(MapDot d)
    {
        return new Point((d.X - cx) * World + ActualWidth / 2, (d.Y - cy) * World + ActualHeight / 2);
    }

    public bool InView(MapDot d)
    {
        Point p = ScreenOf(d);
        return p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight;
    }

    List<MapDot> At(Point where)
    {
        List<MapDot> hits = new List<MapDot>();
        foreach (MapDot d in Dots)
        {
            if (Shows != null && !Shows(d.It.St.Type)) continue;
            Point p = ScreenOf(d);
            if (Math.Abs(p.X - where.X) <= 9 && Math.Abs(p.Y - where.Y) <= 9) hits.Add(d);
        }
        hits.Sort(delegate(MapDot a, MapDot b) { return a.Pri != b.Pri ? a.Pri.CompareTo(b.Pri) : b.It.Clicks.CompareTo(a.It.Clicks); });
        return hits;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
        if (w < 1 || h < 1) return;
        double left = Math.Round(cx * World - w / 2), top = Math.Round(cy * World - h / 2);
        int n = 1 << Zoom;
        for (int ty = (int)Math.Floor(top / 256); ty <= (int)Math.Floor((top + h) / 256); ty++)
        {
            if (ty < 0 || ty >= n) continue;
            for (int tx = (int)Math.Floor(left / 256); tx <= (int)Math.Floor((left + w) / 256); tx++)
            {
                int wx = ((tx % n) + n) % n;
                Rect r = new Rect(tx * 256 - left, ty * 256 - top, 256.6, 256.6);
                BitmapSource img = Tiles.Get(Zoom, wx, ty);
                if (img == null)
                {
                    // until it arrives, stretch the piece of the zoomed-out tile we already have
                    BitmapSource up = Tiles.Peek(Zoom - 1, wx / 2, ty / 2);
                    if (up != null && up.PixelWidth == 256) img = new CroppedBitmap(up, new Int32Rect((wx % 2) * 128, (ty % 2) * 128, 128, 128));
                }
                if (img != null) dc.DrawImage(img, r);
            }
        }

        // one marker per small square of the screen; the more urgent type wins
        Dictionary<long, MapDot> cells = new Dictionary<long, MapDot>();
        foreach (MapDot d in Dots)
        {
            if (Shows != null && !Shows(d.It.St.Type)) continue;
            Point p = ScreenOf(d);
            if (p.X < -8 || p.Y < -8 || p.X > w + 8 || p.Y > h + 8) continue;
            long key = ((long)(p.X / 7) << 20) + (long)(p.Y / 7);
            MapDot cur;
            if (!cells.TryGetValue(key, out cur) || d.Pri < cur.Pri) cells[key] = d;
        }
        List<MapDot> show = new List<MapDot>(cells.Values);
        show.Sort(delegate(MapDot a, MapDot b) { return b.Pri.CompareTo(a.Pri); });
        Pen edge = new Pen(Ink, 1);
        double size = Zoom < 7 ? 9 : 14;
        foreach (MapDot d in show)
        {
            Point p = ScreenOf(d);
            string kind = d.It.St.Type;
            if (Kinds.IsLive(kind)) dc.DrawRoundedRectangle(Fill(kind), edge, new Rect(p.X - size / 2, p.Y - size / 2, size, size), 3, 3);
            else
            {
                double rad = Zoom < 7 ? 3.5 : 6;
                if (kind == "onair") dc.PushOpacity(0.45);
                dc.DrawEllipse(Fill(kind), edge, p, rad, rad);
                if (kind == "onair") dc.Pop();
            }
        }

        if (hover != null)
        {
            FormattedText ft = Text(hover, 12, Label);
            double x = Math.Min(mouseAt.X + 14, w - ft.Width - 14), y = Math.Max(4, mouseAt.Y - 28);
            dc.DrawRoundedRectangle(LabelBack, null, new Rect(x, y, ft.Width + 12, ft.Height + 6), 5, 5);
            dc.DrawText(ft, new Point(x + 6, y + 3));
        }
        FormattedText credit = Text("\u00A9 OpenStreetMap contributors", 10, Label);
        dc.DrawRectangle(LabelBack, null, new Rect(w - credit.Width - 10, h - credit.Height - 4, credit.Width + 10, credit.Height + 4));
        dc.DrawText(credit, new Point(w - credit.Width - 5, h - credit.Height - 2));
    }

    static FormattedText Text(string s, double size, Brush b)
    {
        return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, b);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (e.ClickCount == 2) { ZoomBy(1, e.GetPosition(this)); return; }
        dragFrom = e.GetPosition(this);
        dragging = true;
        moved = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        mouseAt = e.GetPosition(this);
        if (dragging)
        {
            double dx = mouseAt.X - dragFrom.X, dy = mouseAt.Y - dragFrom.Y;
            if (!moved && Math.Abs(dx) + Math.Abs(dy) < 4) return;
            moved = true;
            hover = null;
            cx = Wrap(cx - dx / World);
            cy = Clamp(cy - dy / World);
            dragFrom = mouseAt;
            InvalidateVisual();
            return;
        }
        List<MapDot> hits = At(mouseAt);
        string t = hits.Count == 0 ? null : hits[0].It.St.Name + (hits.Count > 1 ? "  +" + (hits.Count - 1) + " more" : "");
        if (t != null || hover != null) { hover = t; InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!dragging) return;
        dragging = false;
        ReleaseMouseCapture();
        if (moved) { Changed(); return; }
        List<RbItem> items = new List<RbItem>();
        foreach (MapDot d in At(e.GetPosition(this))) items.Add(d.It);
        Action<List<RbItem>> a = Picked;
        if (a != null) a(items);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); dragging = false; }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (hover != null) { hover = null; InvalidateVisual(); }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomBy(e.Delta > 0 ? 1 : -1, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        Changed();
    }
}

// ---------- the map window: small beside the player, or full screen ----------

partial class RadioApp
{
    Window mapWin;
    MapView mapView;
    bool mapFull, mapHidPlayer;
    ColumnDefinition mapSideCol;
    Border mapSide, mapPick;
    ListBox mapList, mapPickList;
    TextBlock mapStatus, mapNow, mapPickTitle;
    Button mapPlay, mapExpand, mapOnly;
    Slider mapVol;
    TextBox mapPlace, mapFilter;
    DispatcherTimer mapTimer;
    readonly Dictionary<string, MapDot> mapDots = new Dictionary<string, MapDot>();
    readonly HashSet<string> mapHidden = new HashSet<string>();
    readonly HashSet<string> mapGone = new HashSet<string>();
    readonly Dictionary<string, Button> mapChips = new Dictionary<string, Button>();
    readonly HashSet<string> mapCountries = new HashSet<string>();
    int mapLoading, mapOnlyState;
    string mapLocalFor = "";

    void OpenMap()
    {
        if (mapWin != null)
        {
            mapWin.WindowState = mapFull ? WindowState.Maximized : WindowState.Normal;
            mapWin.Activate();
            return;
        }
        try { BuildMap(); }
        catch (Exception ex) { SetStatus("Couldn't open the map: " + ex.Message); Log("map failed: " + ex); mapWin = null; }
    }

    TextBox MapBox(string tip)
    {
        return new TextBox { Background = Br("#1D212C"), Foreground = Br("#EDEFF4"), CaretBrush = Br("#EDEFF4"), BorderBrush = Br("#2A2F3A"), Padding = new Thickness(6), FontSize = 13, ToolTip = tip };
    }

    void BuildMap()
    {
        Brush bg = Br("#161922"), panel = Br("#1D212C"), fg = Br("#EDEFF4"), dim = Br("#8A93A6"), line = Br("#2A2F3A");
        mapDots.Clear(); mapGone.Clear(); mapCountries.Clear(); mapChips.Clear();
        mapLoading = 0; mapLocalFor = ""; mapFull = false; mapHidPlayer = false;

        Window w = new Window();
        mapWin = w;
        w.Title = AppInfo.Name + " - Map";
        w.Width = 600; w.Height = 520;
        w.WindowStyle = WindowStyle.None;
        w.ResizeMode = ResizeMode.CanMinimize;
        w.Background = bg; w.Foreground = fg;
        w.FontFamily = new FontFamily("Segoe UI");
        w.Icon = win.Icon;
        w.Topmost = topmost;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        Rect wa = SystemParameters.WorkArea;
        if (win.IsVisible)
        {
            w.Left = win.Left - w.Width - 8 >= wa.Left ? win.Left - w.Width - 8 : Math.Min(win.Left + win.Width + 8, wa.Right - w.Width);
            w.Top = Math.Max(wa.Top, Math.Min(win.Top + win.Height - w.Height, wa.Bottom - w.Height));
        }
        else { w.Left = wa.Left + (wa.Width - w.Width) / 2; w.Top = wa.Top + (wa.Height - w.Height) / 2; }

        DockPanel root = new DockPanel();

        // header
        DockPanel head = new DockPanel { Height = 34, Background = panel, LastChildFill = true };
        Button close = HeadBtn("\u2715");
        mapExpand = HeadBtn("\u26F6  Full screen");
        mapOnly = HeadBtn("All types");
        Button here = HeadBtn("Near me");
        Button zin = HeadBtn("+");
        Button zout = HeadBtn("\u2212");
        close.ToolTip = "Close the map";
        mapOnly.ToolTip = "Switch between everything, live radio traffic only, and broadcast stations only";
        foreach (Button b in new Button[] { close, mapExpand, zin, zout, here, mapOnly })
        {
            DockPanel.SetDock(b, Dock.Right);
            head.Children.Add(b);
        }
        head.Children.Add(new TextBlock { Text = "Radio map", Foreground = dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
        head.MouseLeftButtonDown += delegate(object o, MouseButtonEventArgs e) { if (!mapFull && e.ButtonState == MouseButtonState.Pressed) w.DragMove(); };
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        // now playing
        DockPanel bar = new DockPanel { Background = panel, Height = 42 };
        mapPlay = new Button { Content = "\u25B6", Width = 40, Height = 30, Margin = new Thickness(8, 0, 8, 0), Background = Br("#2F6FED") };
        mapVol = new Slider { Minimum = 0, Maximum = 1, Value = volume, Width = 140, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 12, 0) };
        mapNow = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
        DockPanel.SetDock(mapPlay, Dock.Left);
        DockPanel.SetDock(mapVol, Dock.Right);
        bar.Children.Add(mapPlay); bar.Children.Add(mapVol); bar.Children.Add(mapNow);
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);

        Grid body = new Grid();
        mapSideCol = new ColumnDefinition { Width = new GridLength(0) };
        body.ColumnDefinitions.Add(mapSideCol);
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // side panel (full screen only)
        DockPanel side = new DockPanel();
        DockPanel placeRow = new DockPanel { Margin = new Thickness(10, 10, 10, 6) };
        Button go = new Button { Content = "Go", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4), Background = Br("#2F6FED") };
        mapPlace = MapBox("City, state or ZIP, then Enter");
        DockPanel.SetDock(go, Dock.Right);
        placeRow.Children.Add(go); placeRow.Children.Add(mapPlace);
        DockPanel.SetDock(placeRow, Dock.Top);
        side.Children.Add(placeRow);
        side.Children.Add(Top(new TextBlock { Text = "Filter by name, call letters or frequency", Foreground = dim, FontSize = 11, Margin = new Thickness(10, 0, 10, 2) }));
        mapFilter = MapBox("Only show stations containing this");
        mapFilter.Margin = new Thickness(10, 0, 10, 6);
        side.Children.Add(Top(mapFilter));
        WrapPanel chips = new WrapPanel { Margin = new Thickness(8, 0, 8, 4) };
        foreach (string k in KindOrder)
        {
            string kind = k;
            StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(Kinds.IsLive(kind) ? 2 : 5), Background = Br(Kinds.Color(kind)), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = Kinds.Label(kind), FontSize = 11 });
            Button chip = new Button { Content = sp, Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(2) };
            chip.Click += delegate
            {
                if (!mapHidden.Remove(kind)) mapHidden.Add(kind);
                MapFiltersChanged();
            };
            mapChips[kind] = chip;
            chips.Children.Add(chip);
        }
        side.Children.Add(Top(chips));
        mapStatus = new TextBlock { Foreground = dim, FontSize = 11, Margin = new Thickness(10, 0, 10, 4), TextWrapping = TextWrapping.Wrap };
        side.Children.Add(Top(mapStatus));
        mapList = new ListBox { Background = panel, BorderThickness = new Thickness(0), Foreground = fg, ItemTemplate = StationTemplate() };
        ScrollViewer.SetHorizontalScrollBarVisibility(mapList, ScrollBarVisibility.Disabled);
        side.Children.Add(mapList);
        mapSide = new Border { BorderBrush = line, BorderThickness = new Thickness(0, 0, 1, 0), Child = side, Visibility = Visibility.Collapsed };
        body.Children.Add(mapSide);

        // map, with the "stations here" card on top
        Grid mapBox = new Grid();
        Grid.SetColumn(mapBox, 1);
        mapView = new MapView();
        mapView.Shows = delegate(string kind) { return !mapHidden.Contains(kind); };
        mapBox.Children.Add(mapView);
        DockPanel pick = new DockPanel();
        DockPanel pickHead = new DockPanel();
        Button pickClose = HeadBtn("\u2715");
        DockPanel.SetDock(pickClose, Dock.Right);
        mapPickTitle = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), FontSize = 12, Foreground = dim };
        pickHead.Children.Add(pickClose); pickHead.Children.Add(mapPickTitle);
        DockPanel.SetDock(pickHead, Dock.Top);
        pick.Children.Add(pickHead);
        mapPickList = new ListBox { Background = panel, BorderThickness = new Thickness(0), Foreground = fg, ItemTemplate = StationTemplate(), MaxHeight = 320 };
        ScrollViewer.SetHorizontalScrollBarVisibility(mapPickList, ScrollBarVisibility.Disabled);
        pick.Children.Add(mapPickList);
        mapPick = new Border { Child = pick, Width = 280, Background = panel, BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(0, 0, 0, 6), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(10), Visibility = Visibility.Collapsed };
        mapBox.Children.Add(mapPick);
        body.Children.Add(mapBox);
        root.Children.Add(body);
        w.Content = new Border { BorderBrush = line, BorderThickness = new Thickness(1), Child = root };

        // events
        close.Click += delegate { w.Close(); };
        mapExpand.Click += delegate { SetMapFull(!mapFull); };
        zin.Click += delegate { mapView.ZoomBy(1); };
        zout.Click += delegate { mapView.ZoomBy(-1); };
        here.Click += delegate
        {
            if (hasHome) mapView.Go(homeLat, homeLon, 10);
            else { SetMapStatus("Asking Windows for your location\u2026"); FindPcLocation(delegate(bool ok) { if (mapWin != w) return; if (ok) mapView.Go(homeLat, homeLon, 10); else { SetMapFull(true); SetMapStatus("Windows didn't give a location. Type your city or ZIP and press Enter."); } }); }
        };
        mapOnly.Click += delegate
        {
            mapOnlyState = (mapOnlyState + 1) % 3;
            mapHidden.Clear();
            foreach (string k in KindOrder) if (mapOnlyState == 1 && !Kinds.IsLive(k) || mapOnlyState == 2 && Kinds.IsLive(k)) mapHidden.Add(k);
            MapFiltersChanged();
        };
        mapPlay.Click += delegate { TogglePlay(); };
        mapVol.ValueChanged += delegate { if (Math.Abs(vol.Value - mapVol.Value) > 0.0001) vol.Value = mapVol.Value; };
        go.Click += delegate { MapGoPlace(); };
        mapPlace.KeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Enter) MapGoPlace(); };
        mapFilter.TextChanged += delegate { mapTimer.Stop(); mapTimer.Start(); };
        pickClose.Click += delegate { mapPick.Visibility = Visibility.Collapsed; };
        mapView.Picked += ShowPick;
        mapView.ViewChanged += delegate { if (mapTimer != null) { mapTimer.Stop(); mapTimer.Start(); } };
        WireClicks(mapList);
        WireClicks(mapPickList);
        w.PreviewKeyDown += delegate(object o, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            if (mapPick.Visibility == Visibility.Visible) mapPick.Visibility = Visibility.Collapsed;
            else if (mapFull) SetMapFull(false);
            else w.Close();
            e.Handled = true;
        };

        mapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        mapTimer.Tick += delegate { mapTimer.Stop(); ApplyNameFilter(); RefreshMapList(); LoadMapLocal(); };

        DispatcherTimer nowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        nowTimer.Tick += delegate { UpdateMapNow(); };
        nowTimer.Start();

        Action redrawPending = null;
        int queued = 0;
        redrawPending = delegate
        {
            if (Interlocked.Exchange(ref queued, 1) == 1) return;
            w.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { Interlocked.Exchange(ref queued, 0); if (mapWin == w) mapView.InvalidateVisual(); }));
        };
        Tiles.Arrived = redrawPending;

        w.Closed += delegate
        {
            nowTimer.Stop();
            mapTimer.Stop();
            Tiles.Arrived = null;
            Tiles.Clear();
            mapDots.Clear();
            if (mapView != null) mapView.Dots = new List<MapDot>();
            mapWin = null;
            if (mapHidPlayer && !dockMode) { mapHidPlayer = false; win.Show(); }
        };

        if (hasHome) mapView.Go(homeLat, homeLon, 9);
        MapFiltersChanged();
        UpdateMapNow();
        w.Show();
        w.Activate();

        LoadMapData(w, hasHome ? homeCc : "US");
        foreach (string s in liveSources)
        {
            string src = s;
            MapAdd(w, delegate { return LoadLive(src); }, null);
        }
    }

    static UIElement Top(UIElement e) { DockPanel.SetDock(e, Dock.Top); return e; }

    void SetMapFull(bool full)
    {
        if (mapWin == null) return;
        mapFull = full;
        if (full)
        {
            mapSideCol.Width = new GridLength(330);
            mapSide.Visibility = Visibility.Visible;
            mapExpand.Content = "\u2199  Smaller";
            mapWin.Topmost = false;
            if (win.IsVisible) { mapHidPlayer = true; win.Hide(); }
            mapWin.WindowState = WindowState.Maximized;
        }
        else
        {
            mapWin.WindowState = WindowState.Normal;
            mapSideCol.Width = new GridLength(0);
            mapSide.Visibility = Visibility.Collapsed;
            mapExpand.Content = "\u26F6  Full screen";
            mapWin.Topmost = topmost;
            if (mapHidPlayer && !dockMode) { mapHidPlayer = false; win.Show(); }
        }
        mapTimer.Stop();
        mapTimer.Start();
    }

    void SetMapStatus(string t)
    {
        if (mapWin == null) return;
        mapStatus.Text = t;
        if (!mapFull) mapNow.Text = t;
    }

    void UpdateMapNow()
    {
        if (mapWin == null) return;
        mapPlay.Content = playing && !paused ? "\u275A\u275A" : "\u25B6";
        if (Math.Abs(mapVol.Value - volume) > 0.0001) mapVol.Value = volume;
        string t;
        if (current == null) t = mapLoading > 0 ? "Loading stations\u2026" : "Click a dot to see what's there";
        else if (failMsg.Length > 0 && !playing) t = "Couldn't play " + current.Name + ": " + failMsg;
        else t = current.Name + (playing ? (paused ? "  (paused)" : opened ? "" : "  (connecting\u2026)") : "  (stopped)");
        mapNow.Text = t;
    }

    static int Priority(string kind) { int i = Array.IndexOf(KindOrder, kind); return i < 0 ? KindOrder.Length : i; }

    // fetch in the background, then put the result on the map (if that map is still open)
    void MapAdd(Window w, Func<List<RbItem>> fetch, List<string> replaced)
    {
        mapLoading++;
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<RbItem> items = null;
            try { items = fetch(); }
            catch (Exception ex) { Log("map data: " + ex.Message); }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (mapWin != w) return;
                mapLoading--;
                if (replaced != null) foreach (string id in replaced) { mapGone.Add(id); mapDots.Remove(id); }
                if (items == null) SetMapStatus("Some stations couldn't be loaded. Check your connection and reopen the map.");
                else
                    foreach (RbItem it in items)
                    {
                        if (!it.Has || mapGone.Contains(it.St.Id)) continue;
                        double lat = it.Lat, lon = it.Lon;
                        mapDots[it.St.Id] = new MapDot { It = it, X = MapView.Nx(lon), Y = MapView.Ny(lat), Pri = Priority(it.St.Type) };
                    }
                ApplyNameFilter();
                RefreshMapList();
                UpdateMapNow();
            }));
        });
    }

    void LoadMapData(Window w, string cc)
    {
        if (!mapCountries.Add(cc)) return;
        SetMapStatus("Loading stations\u2026");
        MapAdd(w, delegate
        {
            List<RbItem> l = LoadCountry(cc);
            if (l.Count == 0) throw new Exception("no stations returned");
            return l;
        }, null);
    }

    // zoomed in on a town: add what TuneIn and the FCC list know about it
    void LoadMapLocal()
    {
        if (mapWin == null || mapView.Zoom < 9) return;
        double lat = mapView.CenterLat, lon = mapView.CenterLon;
        string key = lat.ToString("0.0", CultureInfo.InvariantCulture) + "," + lon.ToString("0.0", CultureInfo.InvariantCulture);
        if (key == mapLocalFor) return;
        mapLocalFor = key;
        List<string> replaced = new List<string>();
        MapAdd(mapWin, delegate { return LocalAround(lat, lon, replaced); }, replaced);
    }

    void ApplyNameFilter()
    {
        if (mapWin == null) return;
        string f = mapFilter.Text.Trim();
        List<MapDot> l = new List<MapDot>(mapDots.Count);
        foreach (MapDot d in mapDots.Values)
            if (f.Length == 0 || (d.It.St.Name + " " + d.It.State).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0) l.Add(d);
        mapView.Dots = l;
        mapView.InvalidateVisual();
    }

    void MapFiltersChanged()
    {
        foreach (KeyValuePair<string, Button> c in mapChips) c.Value.Opacity = mapHidden.Contains(c.Key) ? 0.35 : 1;
        mapOnly.Content = mapHidden.Count == 0 ? "All types" : mapOnlyState == 1 ? "Live radio" : mapOnlyState == 2 ? "Broadcast" : "Filtered";
        mapView.InvalidateVisual();
        RefreshMapList();
    }

    // the list beside the full-screen map: what is on screen, grouped by type
    void RefreshMapList()
    {
        if (mapWin == null || !mapFull) return;
        Dictionary<string, List<RbItem>> by = new Dictionary<string, List<RbItem>>();
        int total = 0;
        foreach (MapDot d in mapView.Dots)
        {
            string kind = d.It.St.Type;
            if (mapHidden.Contains(kind) || !mapView.InView(d)) continue;
            List<RbItem> l;
            if (!by.TryGetValue(kind, out l)) { l = new List<RbItem>(); by[kind] = l; }
            l.Add(d.It);
            total++;
        }
        List<Station> rows = new List<Station>();
        foreach (string kind in KindOrder)
        {
            List<RbItem> l;
            if (!by.TryGetValue(kind, out l)) continue;
            l.Sort(delegate(RbItem a, RbItem b) { return b.Clicks.CompareTo(a.Clicks); });
            rows.Add(Head(Kinds.Label(kind) + "  (" + l.Count + ")"));
            for (int i = 0; i < l.Count && i < 30; i++) rows.Add(RowFor(l[i]));
        }
        mapList.ItemsSource = rows;
        mapStatus.Text = total + " on screen" + (mapLoading > 0 ? " \u00B7 still loading" : "") + (mapView.Zoom < 9 ? " \u00B7 zoom in to add small local stations" : "");
    }

    void ShowPick(List<RbItem> items)
    {
        if (items.Count == 0) { mapPick.Visibility = Visibility.Collapsed; return; }
        List<Station> rows = new List<Station>();
        for (int i = 0; i < items.Count && i < 200; i++) rows.Add(RowFor(items[i]));
        mapPickList.ItemsSource = rows;
        mapPickTitle.Text = items.Count == 1 ? "1 station here" : items.Count + " stations here";
        mapPick.Visibility = Visibility.Visible;
    }

    // in the map's lists a single click plays
    void WireClicks(ListBox box)
    {
        box.PreviewMouseLeftButtonUp += delegate(object o, MouseButtonEventArgs e)
        {
            DependencyObject src = e.OriginalSource as DependencyObject;
            ListBoxItem item = src == null ? null : ItemsControl.ContainerFromElement(box, src) as ListBoxItem;
            Station s = item == null ? null : item.Content as Station;
            if (s != null && !s.Header && s.Id.Length > 0) { Play(s); UpdateMapNow(); }
        };
    }

    void MapGoPlace()
    {
        string q = mapPlace.Text.Trim();
        if (q.Length == 0) return;
        Window w = mapWin;
        SetMapStatus("Finding " + q + "\u2026");
        ThreadPool.QueueUserWorkItem(delegate
        {
            GeoHit g = null;
            try { g = Geocode(q); } catch (Exception ex) { Log("map geocode: " + ex.Message); }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (mapWin != w) return;
                if (g == null) { SetMapStatus("Couldn't find that place"); return; }
                if (!hasHome && !g.IsState) SetHome(g);
                mapView.Go(g.Lat, g.Lon, g.IsState ? 6 : 10);
                LoadMapData(w, g.Cc.ToUpperInvariant());
            }));
        });
    }
}
