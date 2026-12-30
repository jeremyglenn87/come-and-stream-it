using System;
using System.Collections.Generic;
using System.Device.Location;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;

// "Near me" and "Browse": pick a station without searching for it.

partial class RadioApp
{
    static readonly string[] KindOrder = { "safety", "air", "wx", "ham", "rail", "sdr", "music", "news", "sports", "faith", "onair" };

    class Page { public string Title; public Func<List<Station>> Build; }

    readonly List<Page> trail = new List<Page>();
    List<Station> page = new List<Station>();
    int pageGen;

    bool hasHome;
    double homeLat, homeLon;
    string homeName = "", homeCc = "US";

    // ---------- row types ----------

    static Station Folder(string title, string note, string color, Action open)
    {
        return new Station { Id = "", Name = title, Note = note, Color2 = color, Open = open };
    }

    static Station Head(string text) { return new Station { Id = "", Name = text, Note = "", Header = true }; }

    static Station Info(string text) { return new Station { Id = "", Name = text, Note = "", Header = true, Plain = true }; }

    static Station RowFor(RbItem it)
    {
        string d = Fmt(it).Trim();
        if (d.Length == 0 || d == "\u00B7") d = it.St.Sub ?? "";
        return it.St.Copy(d.TrimEnd(' ', '\u00B7'));
    }

    static List<Station> Rows(List<RbItem> items)
    {
        List<RbItem> l = new List<RbItem>(items);
        l.Sort(delegate(RbItem a, RbItem b) { return a.Clicks != b.Clicks ? b.Clicks.CompareTo(a.Clicks) : string.Compare(a.St.Name, b.St.Name, StringComparison.OrdinalIgnoreCase); });
        List<Station> rows = new List<Station>();
        for (int i = 0; i < l.Count && i < 300; i++) rows.Add(RowFor(l[i]));
        if (l.Count > 300) rows.Add(Info("Showing the 300 most popular of " + l.Count + ". Pick a state to see the rest."));
        return rows;
    }

    // build a page off the screen thread, showing a note meanwhile
    void LoadPage(Func<List<Station>> build, string waiting)
    {
        int gen = ++pageGen;
        page = new List<Station> { Info(waiting) };
        RefreshList();
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<Station> rows;
            try { rows = build(); }
            catch (Exception ex) { Log("browse: " + ex.Message); rows = new List<Station> { Info("Couldn't load that: " + ex.Message) }; }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (gen != pageGen) return;
                page = rows;
                RefreshList();
                if (list.Items.Count > 0) list.ScrollIntoView(list.Items[0]);
            }));
        });
    }

    // ---------- browse ----------

    void Push(string title, Func<List<Station>> build)
    {
        win.Dispatcher.BeginInvoke(new Action(delegate
        {
            trail.Add(new Page { Title = title, Build = build });
            ShowBrowse();
        }));
    }

    void Back()
    {
        if (trail.Count > 0) trail.RemoveAt(trail.Count - 1);
        ShowBrowse();
    }

    void ShowBrowse()
    {
        if (trail.Count == 0)
        {
            pageGen++;
            page = BrowseRoot();
            RefreshList();
            return;
        }
        Page p = trail[trail.Count - 1];
        LoadPage(delegate
        {
            List<Station> rows = new List<Station> { Folder("\u2039  Back", p.Title, "#8A93A6", Back) };
            rows.AddRange(p.Build());
            return rows;
        }, "Loading " + p.Title + "\u2026 (the first time can take a minute)");
    }

    Station KindFolder(string kind, string note)
    {
        string label = Kinds.Label(kind);
        return Folder(label, note, Kinds.Color(kind), delegate { Push(label, delegate { return KindPage(kind); }); });
    }

    List<Station> BrowseRoot()
    {
        List<Station> r = new List<Station>();
        r.Add(Head("Live radio traffic"));
        r.Add(KindFolder("safety", "Scanner streams and scanner sites"));
        r.Add(KindFolder("air", "Tower and approach radio"));
        r.Add(KindFolder("wx", "NOAA all-hazards broadcasts"));
        r.Add(KindFolder("ham", "Amateur repeaters"));
        r.Add(KindFolder("rail", "Railroad and marine channels"));
        r.Add(KindFolder("sdr", "Radios you can tune yourself"));
        r.Add(Head("Broadcast stations (US)"));
        r.Add(KindFolder("music", "By style of music"));
        r.Add(KindFolder("news", "By state"));
        r.Add(KindFolder("sports", "By state"));
        r.Add(KindFolder("faith", "By state"));
        r.Add(Head("Or"));
        r.Add(Folder("Browse by state", "Everything in one state", "#2F6FED", delegate { Push("States", StatePage); }));
        return r;
    }

    // every US broadcast station plus the live-traffic streams
    List<RbItem> Pool()
    {
        List<RbItem> all = new List<RbItem>(LoadCountry("US"));
        all.AddRange(LoadAllLive());
        return all;
    }

    List<RbItem> OfKind(string kind)
    {
        List<RbItem> l = new List<RbItem>();
        foreach (RbItem it in Pool()) if (it.St.Type == kind) l.Add(it);
        return l;
    }

    static List<Station> SiteLinks(string kind)
    {
        List<Station> r = new List<Station>();
        if (kind == "safety")
        {
            r.Add(new Station { Id = "web:https://www.broadcastify.com/listen/", Name = "Broadcastify: all scanner feeds", Sub = "Opens in your browser", Type = "safety" });
            r.Add(new Station { Id = "web:https://openmhz.com/systems", Name = "OpenMHz recorded scanner calls", Sub = "Opens in your browser", Type = "safety" });
        }
        if (kind == "air") r.Add(new Station { Id = "web:https://www.liveatc.net/", Name = "LiveATC: airport radio", Sub = "Opens in your browser", Type = "air" });
        return r;
    }

    static readonly string[][] genres = {
        new string[] { "Country", @"country|bluegrass|americana|red dirt|texas" },
        new string[] { "Hip hop and R&B", @"hip ?hop|\brap\b|r&b|rnb|urban|soul|funk" },
        new string[] { "Latin and Spanish", @"latin|spanish|espa|tejano|regional mex|salsa|reggaeton|ranchera|norte" },
        new string[] { "Classic hits and oldies", @"oldies|classic hits|\b[5-9]0'?s\b|retro|throwback" },
        new string[] { "Rock", @"rock|metal|punk|alternative|grunge|indie" },
        new string[] { "Pop and top 40", @"\bpop\b|top ?40|\bhits\b|\bchr\b|adult contemporary|hot ac" },
        new string[] { "Jazz and blues", @"jazz|blues|swing" },
        new string[] { "Classical", @"classical|opera|symphon|baroque" },
        new string[] { "Electronic and dance", @"electro|dance|house|techno|trance|\bedm\b|ambient|lounge|chill" }
    };
    const string OtherMusic = "Everything else";

    static string Genre(RbItem it)
    {
        foreach (string text in new string[] { it.Tags, it.St.Name })
            foreach (string[] g in genres)
                if (Regex.IsMatch(text ?? "", g[1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return g[0];
        return OtherMusic;
    }

    List<Station> KindPage(string kind)
    {
        List<RbItem> items = OfKind(kind);
        if (kind == "music")
        {
            Dictionary<string, List<RbItem>> by = new Dictionary<string, List<RbItem>>();
            foreach (RbItem it in items)
            {
                string g = Genre(it);
                if (!by.ContainsKey(g)) by[g] = new List<RbItem>();
                by[g].Add(it);
            }
            List<Station> rows = new List<Station>();
            List<string> names = new List<string>();
            foreach (string[] g in genres) names.Add(g[0]);
            names.Add(OtherMusic);
            foreach (string n in names)
            {
                List<RbItem> l;
                if (!by.TryGetValue(n, out l)) continue;
                string name = n;
                rows.Add(Folder(name, l.Count + " stations", Kinds.Color("music"), delegate { Push(name, delegate { return ByState(name, l); }); }));
            }
            return rows;
        }
        List<Station> res = SiteLinks(kind);
        res.AddRange(ByState(Kinds.Label(kind), items));
        if (res.Count == 0) res.Add(Info("No direct streams listed for this type right now."));
        return res;
    }

    // long lists are split up by state
    List<Station> ByState(string title, List<RbItem> items)
    {
        if (items.Count <= 60) return Rows(items);
        SortedDictionary<string, List<RbItem>> by = new SortedDictionary<string, List<RbItem>>(StringComparer.OrdinalIgnoreCase);
        List<RbItem> other = new List<RbItem>();
        foreach (RbItem it in items)
        {
            if (it.Cc != "US" && it.Cc.Length > 0 || it.Admin.Length != 2 || CityDb.StateName(it.Admin) == it.Admin) { other.Add(it); continue; }
            string st = CityDb.StateName(it.Admin);
            if (!by.ContainsKey(st)) by[st] = new List<RbItem>();
            by[st].Add(it);
        }
        List<Station> rows = new List<Station>();
        rows.Add(Folder("Most popular", "From anywhere", "#2F6FED", delegate { Push(title + ", most popular", delegate { return Rows(items); }); }));
        foreach (KeyValuePair<string, List<RbItem>> kv in by)
        {
            string st = kv.Key;
            List<RbItem> l = kv.Value;
            rows.Add(Folder(st, l.Count + (l.Count == 1 ? " station" : " stations"), "#8A93A6", delegate { Push(title + " in " + st, delegate { return Rows(l); }); }));
        }
        if (other.Count > 0) rows.Add(Folder("Other places", other.Count + " outside the US or location unknown", "#8A93A6", delegate { Push(title + ", other places", delegate { return Rows(other); }); }));
        return rows;
    }

    List<Station> StatePage()
    {
        List<string> names = new List<string>(CityDb.StateNames());
        names.Sort(StringComparer.OrdinalIgnoreCase);
        List<Station> rows = new List<Station>();
        foreach (string n in names)
        {
            string name = n;
            rows.Add(Folder(name, "", "#8A93A6", delegate { Push(name, delegate { return OneState(name); }); }));
        }
        return rows;
    }

    List<Station> OneState(string name)
    {
        string code = CityDb.StateCode(name);
        Dictionary<string, List<RbItem>> by = new Dictionary<string, List<RbItem>>();
        foreach (RbItem it in Pool())
        {
            if (it.Admin != code) continue;
            if (!by.ContainsKey(it.St.Type)) by[it.St.Type] = new List<RbItem>();
            by[it.St.Type].Add(it);
        }
        List<Station> rows = new List<Station>();
        foreach (string k in KindOrder)
        {
            List<RbItem> l;
            if (!by.TryGetValue(k, out l)) continue;
            string label = Kinds.Label(k);
            rows.Add(Folder(label, l.Count.ToString(), Kinds.Color(k), delegate { Push(label + " in " + name, delegate { return Rows(l); }); }));
        }
        if (rows.Count == 0) rows.Add(Info("Nothing listed for " + name + "."));
        return rows;
    }

    // ---------- near me ----------

    void ShowNear()
    {
        if (!hasHome)
        {
            pageGen++;
            page = new List<Station>
            {
                Head("Where are you?"),
                Folder("Use this PC's location", "Needs Windows location turned on", "#2F6FED", UsePcLocation),
                Info("Or type a city or ZIP in the box above and press Enter.")
            };
            RefreshList();
            return;
        }
        LoadPage(BuildNear, "Finding stations near " + homeName + "\u2026 (the first time can take a minute)");
    }

    Station Away(RbItem it)
    {
        string d = Math.Round(it.Dist) + " mi" + (it.Approx == 1 ? " (town)" : "");
        string more = it.State.Length > 0 ? it.State : it.Codec;
        return it.St.Copy(more.Length > 0 ? d + " \u00B7 " + more : d);
    }

    List<Station> BuildNear()
    {
        double lat = homeLat, lon = homeLon;
        string cc = homeCc, name = homeName;
        Dictionary<string, RbItem> found = new Dictionary<string, RbItem>();
        List<string> replaced = new List<string>();
        foreach (RbItem it in LoadCountry(cc))
            if (it.Has && it.Approx < 2 && Miles(lat, lon, it.Lat, it.Lon) <= 60) found[it.St.Id] = it;
        foreach (RbItem it in LocalAround(lat, lon, replaced))
            if (it.Has && Miles(lat, lon, it.Lat, it.Lon) <= 60) found[it.St.Id] = it;
        foreach (string id in replaced) found.Remove(id);
        foreach (RbItem it in LoadAllLive())
            if (it.Has && it.Approx < 2 && Miles(lat, lon, it.Lat, it.Lon) <= 100) found[it.St.Id] = it;
        List<Station> links = cc == "US" ? NearLinks(lat, lon) : new List<Station>();

        List<Station> rows = new List<Station>();
        rows.Add(Folder("Change location", "Showing around " + name, "#2F6FED", ClearHome));
        foreach (string k in KindOrder)
        {
            List<RbItem> l = new List<RbItem>();
            foreach (RbItem it in found.Values) if (it.St.Type == k) { it.Dist = Miles(lat, lon, it.Lat, it.Lon); l.Add(it); }
            List<Station> extra = new List<Station>();
            foreach (Station s in links) if (s.Type == k) extra.Add(s);
            if (l.Count == 0 && extra.Count == 0) continue;
            l.Sort(delegate(RbItem a, RbItem b) { int c = a.Dist.CompareTo(b.Dist); return c != 0 ? c : b.Clicks.CompareTo(a.Clicks); });
            List<Station> all = new List<Station>();
            foreach (RbItem it in l) all.Add(Away(it));
            rows.Add(Head(Kinds.Label(k)));
            for (int i = 0; i < all.Count && i < 8; i++) rows.Add(all[i]);
            rows.AddRange(extra);
            if (all.Count > 8)
            {
                string label = Kinds.Label(k);
                ShowAllRow(rows, "All " + all.Count + " " + label.ToLowerInvariant(), Kinds.Color(k), all);
            }
        }
        if (found.Count == 0) rows.Add(Info("No streams listed close by. Try the map and zoom out."));
        return rows;
    }

    void ShowAllRow(List<Station> rows, string title, string color, List<Station> all)
    {
        rows.Add(Folder(title, "Show them all", color, delegate
        {
            pageGen++;
            page = new List<Station> { Folder("\u2039  Back", "Near " + homeName, "#8A93A6", ShowNear) };
            page.AddRange(all);
            RefreshList();
            list.ScrollIntoView(list.Items[0]);
        }));
    }

    void ClearHome()
    {
        hasHome = false;
        try { SaveConfig(); } catch { }
        ShowNear();
    }

    void SetHome(double lat, double lon, string name, string cc)
    {
        hasHome = true;
        homeLat = lat; homeLon = lon; homeName = name; homeCc = cc.ToUpperInvariant();
        try { SaveConfig(); } catch { }
    }

    void SetHome(GeoHit g)
    {
        string town = g.City.Length > 0 ? g.City : g.Name.Split(',')[0];
        SetHome(g.Lat, g.Lon, g.State.Length > 0 && g.State != town ? town + ", " + g.State : town, g.Cc);
    }

    void SetHomeFromText(string q)
    {
        LoadPageNote("Finding " + q + "\u2026");
        ThreadPool.QueueUserWorkItem(delegate
        {
            GeoHit g = null;
            try { g = Geocode(q); } catch (Exception ex) { Log("home geocode: " + ex.Message); }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (g == null) { SetStatus("Couldn't find that place"); if (view == "near") ShowNear(); return; }
                SetHome(g);
                txtSearch.Text = "";
                SetStatus("");
                if (view == "near") ShowNear();
            }));
        });
    }

    void LoadPageNote(string text)
    {
        pageGen++;
        page = new List<Station> { Info(text) };
        RefreshList();
    }

    void UsePcLocation()
    {
        LoadPageNote("Asking Windows for your location\u2026");
        FindPcLocation(delegate(bool ok)
        {
            if (view != "near") return;
            ShowNear();
            if (!ok) SetStatus("Windows didn't give a location. Type your city or ZIP.");
        });
    }

    void FindPcLocation(Action<bool> done)
    {
        Thread t = new Thread(delegate()
        {
            bool ok = false;
            double lat = 0, lon = 0;
            string name = "your location", cc = "US";
            try
            {
                using (GeoCoordinateWatcher w = new GeoCoordinateWatcher(GeoPositionAccuracy.Default))
                {
                    w.TryStart(false, TimeSpan.FromSeconds(8));
                    DateTime end = DateTime.UtcNow.AddSeconds(8);
                    while (DateTime.UtcNow < end && w.Permission != GeoPositionPermission.Denied && w.Position.Location.IsUnknown) Thread.Sleep(250);
                    GeoCoordinate c = w.Position.Location;
                    if (!c.IsUnknown)
                    {
                        lat = c.Latitude; lon = c.Longitude; ok = true;
                        List<GeoHit> towns = CityDb.Towns(lat, lon);
                        if (towns.Count > 0) { name = towns[0].City + ", " + towns[0].State; cc = towns[0].Cc; }
                    }
                }
            }
            catch (Exception ex) { Log("windows location: " + ex.Message); }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (ok) SetHome(lat, lon, name, cc);
                done(ok);
            }));
        });
        t.IsBackground = true;
        t.Start();
    }
}
