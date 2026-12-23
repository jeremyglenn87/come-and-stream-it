using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WF = System.Windows.Forms;
using SD = System.Drawing;

// Come and Stream It - a tiny floating radio player. No ads, no tracking, no extra processes.
// The stream is captured into a temp file, so you can pause / rewind / fast-forward / record.
// Built with the C# compiler that ships with Windows (see build.bat). C# 5 syntax on purpose.

static class AppInfo
{
    public const string Name = "Come and Stream It";
    public const string Id = "ComeAndStreamIt";      // folders and network requests
}

class Station
{
    public string Id;
    public string Name;
    public string Sub;
    public string Url;    // direct stream address (Radio Browser stations)
    public int Kbps;
    public string Logo;
    public string Type = "";    // see Kinds
    public string Title { get { return Name; } }
    public string Dot { get { return Kinds.Color(Type); } }
    public string Line2 { get { return Kinds.Label(Type) + (string.IsNullOrEmpty(Sub) ? "" : "  \u00B7  " + Sub); } }
    public string Display
    {
        get { return string.IsNullOrEmpty(Sub) ? Name : Name + "  \u00B7  " + Sub; }
    }
}

class WebResult
{
    public string Text;
    public string FinalUrl;
    public bool IsAudio;
}

class MetaEvent
{
    public long Pos;
    public string Title;
}

// Pulls the live stream into a temp file and serves it back to the Windows Media Player engine from
// a tiny loopback server, starting wherever we ask. That is what makes pause / rewind / FF possible.
class StreamBuffer
{
    public readonly string FilePath;
    public string ContentType = "audio/mpeg";
    public string Ext = "mp3";
    public string LastError = "";
    public volatile int Failures;
    public volatile bool EverConnected;
    volatile bool ctReady;
    public double ByteRate = 16000;
    public volatile bool RateMeasured;
    public readonly List<MetaEvent> Metas = new List<MetaEvent>();
    public string LocalUrl;

    long len;
    List<string> urls;
    volatile bool stop;
    FileStream wfs;
    TcpListener listener;
    HttpWebResponse curResp;
    int gen;
    Stopwatch watch = new Stopwatch();
    double t2s;
    long lenAt2s;
    string lastTitle = "";

    public long Length { get { return Interlocked.Read(ref len); } }

    public StreamBuffer(List<string> u, int bitrateKbps)
    {
        urls = u;
        if (bitrateKbps > 0) ByteRate = bitrateKbps * 125.0;
        string dir = Path.Combine(Path.GetTempPath(), AppInfo.Id);
        Directory.CreateDirectory(dir);
        FilePath = Path.Combine(dir, "buf-" + Guid.NewGuid().ToString("N") + ".bin");
        wfs = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        LocalUrl = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/live";
        Thread t1 = new Thread(Capture);
        t1.IsBackground = true;
        t1.Start();
        Thread t2 = new Thread(Accept);
        t2.IsBackground = true;
        t2.Start();
    }

    public string TitleAt(long pos)
    {
        lock (Metas)
        {
            string t = null;
            foreach (MetaEvent m in Metas)
            {
                if (m.Pos <= pos) t = m.Title; else break;
            }
            return t;
        }
    }

    void Capture()
    {
        int i = 0;
        while (!stop)
        {
            string url = urls[i % urls.Count];
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "Mozilla/5.0 " + AppInfo.Id + "/1.0";
                req.Headers["Icy-MetaData"] = "1";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.AllowAutoRedirect = true;
                curResp = (HttpWebResponse)req.GetResponse();
                string ct = (curResp.ContentType ?? "").ToLowerInvariant();
                if (ct.StartsWith("text/") || ct.Contains("mpegurl") || ct.Contains("scpls")) throw new Exception("not an audio stream");
                if (ct.Contains("ogg")) throw new Exception("Ogg streams are not supported");
                if (ct.Contains("aac")) { Ext = "aac"; ContentType = curResp.ContentType; }
                else { Ext = "mp3"; ContentType = ct.Length > 0 ? curResp.ContentType : "audio/mpeg"; }
                ctReady = true;
                int metaint = 0;
                int.TryParse(curResp.Headers["icy-metaint"] ?? "0", out metaint);
                Stream st = curResp.GetResponseStream();
                byte[] buf = new byte[8192];
                int untilMeta = metaint;
                watch.Reset();
                watch.Start();
                t2s = 0;
                while (!stop)
                {
                    int want = buf.Length;
                    if (metaint > 0 && untilMeta < want) want = untilMeta;
                    int n = st.Read(buf, 0, want);
                    if (n <= 0) break;
                    wfs.Write(buf, 0, n);
                    wfs.Flush();
                    long nl = Interlocked.Read(ref len) + n;
                    Interlocked.Exchange(ref len, nl);
                    EverConnected = true;
                    Failures = 0;
                    Measure(nl);
                    if (metaint > 0)
                    {
                        untilMeta -= n;
                        if (untilMeta == 0) { ReadMeta(st, nl); untilMeta = metaint; }
                    }
                }
                if (!stop) { LastError = "stream ended"; Failures++; }
            }
            catch (Exception ex)
            {
                if (!stop) { LastError = ex.Message; Failures++; }
            }
            finally
            {
                try { if (curResp != null) curResp.Close(); } catch { }
            }
            if (!stop) { i++; Thread.Sleep(1500); }
        }
    }

    void Measure(long nl)
    {
        double t = watch.Elapsed.TotalSeconds;
        if (t2s == 0 && t >= 2) { t2s = t; lenAt2s = nl; }
        else if (t2s > 0 && t - t2s >= 4)
        {
            double r = (nl - lenAt2s) / (t - t2s);
            if (r > 1000) { ByteRate = r; RateMeasured = true; }
        }
    }

    static bool ReadFull(Stream st, byte[] b, int count)
    {
        int got = 0;
        while (got < count)
        {
            int k = st.Read(b, got, count - got);
            if (k <= 0) return false;
            got += k;
        }
        return true;
    }

    void ReadMeta(Stream st, long pos)
    {
        byte[] one = new byte[1];
        if (!ReadFull(st, one, 1)) throw new Exception("stream ended");
        int size = one[0] * 16;
        if (size == 0) return;
        byte[] mb = new byte[size];
        if (!ReadFull(st, mb, size)) throw new Exception("stream ended");
        string s = Encoding.UTF8.GetString(mb).TrimEnd('\0');
        int a = s.IndexOf("StreamTitle='", StringComparison.Ordinal);
        if (a < 0) return;
        a += 13;
        int b = s.IndexOf("';", a, StringComparison.Ordinal);
        if (b < 0) b = s.LastIndexOf('\'');
        if (b < a) return;
        string title = s.Substring(a, b - a).Trim();
        if (title.Length == 0 || title == lastTitle) return;
        lastTitle = title;
        lock (Metas) { Metas.Add(new MetaEvent { Pos = pos, Title = title }); }
    }

    void Accept()
    {
        while (!stop)
        {
            TcpClient c;
            try { c = listener.AcceptTcpClient(); }
            catch { return; }
            TcpClient cc = c;
            Thread t = new Thread(delegate() { Serve(cc); });
            t.IsBackground = true;
            t.Start();
        }
    }

    static bool HasHeaderEnd(byte[] b, int n)
    {
        for (int i = 3; i < n; i++)
            if (b[i - 3] == 13 && b[i - 2] == 10 && b[i - 1] == 13 && b[i] == 10) return true;
        return false;
    }

    void Serve(TcpClient c)
    {
        int myGen = Interlocked.Increment(ref gen);
        FileStream rfs = null;
        try
        {
            c.NoDelay = true;
            NetworkStream ns = c.GetStream();
            ns.ReadTimeout = 5000;
            byte[] rb = new byte[4096];
            int rn = 0;
            while (rn < rb.Length)
            {
                int k = ns.Read(rb, rn, rb.Length - rn);
                if (k <= 0) break;
                rn += k;
                if (HasHeaderEnd(rb, rn)) break;
            }
            string req = Encoding.ASCII.GetString(rb, 0, rn);
            long pos = 0;
            Match m = Regex.Match(req, @"pos=(\d+)");
            if (m.Success) long.TryParse(m.Groups[1].Value, out pos);
            for (int w = 0; w < 300 && !ctReady && !stop; w++) Thread.Sleep(50);
            string hdr = "HTTP/1.0 200 OK\r\nContent-Type: " + ContentType + "\r\nCache-Control: no-cache\r\nPragma: no-cache\r\nConnection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(hdr);
            ns.Write(hb, 0, hb.Length);
            rfs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Stopwatch sw = Stopwatch.StartNew();
            long sent = 0;
            byte[] buf = new byte[8192];
            while (!stop && myGen == gen)
            {
                long avail = Length - pos;
                double rate = ByteRate;
                // pace at about real time after a short burst, so the player never runs far ahead of "now"
                long allowed = (long)(4.0 * rate + sw.Elapsed.TotalSeconds * rate * 1.03) - sent;
                long n = Math.Min(avail, Math.Min(allowed, (long)buf.Length));
                if (n <= 0) { Thread.Sleep(25); continue; }
                rfs.Seek(pos, SeekOrigin.Begin);
                int rd = rfs.Read(buf, 0, (int)n);
                if (rd <= 0) { Thread.Sleep(25); continue; }
                ns.Write(buf, 0, rd);
                pos += rd;
                sent += rd;
            }
        }
        catch { }
        finally
        {
            try { if (rfs != null) rfs.Close(); } catch { }
            try { c.Close(); } catch { }
        }
    }

    public void SaveRange(long start, long end, string dest)
    {
        using (FileStream rf = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (FileStream of = new FileStream(dest, FileMode.Create, FileAccess.Write))
        {
            rf.Seek(start, SeekOrigin.Begin);
            byte[] b = new byte[65536];
            long left = end - start;
            while (left > 0)
            {
                int n = rf.Read(b, 0, (int)Math.Min((long)b.Length, left));
                if (n <= 0) break;
                of.Write(b, 0, n);
                left -= n;
            }
        }
    }

    public void Dispose()
    {
        stop = true;
        try { listener.Stop(); } catch { }
        try { if (curResp != null) curResp.Close(); } catch { }
        try { wfs.Close(); } catch { }
        string f = FilePath;
        ThreadPool.QueueUserWorkItem(delegate
        {
            for (int i = 0; i < 6; i++)
            {
                Thread.Sleep(1500);
                try { File.Delete(f); return; } catch { }
            }
        });
    }
}

// What sort of radio a station is. The first six are live radio traffic, the rest are broadcasters.
static class Kinds
{
    static readonly string[][] all = {
        new string[] { "safety", "Police, fire & EMS", "#FF5A5F" },
        new string[] { "air", "Air traffic", "#35C9E8" },
        new string[] { "wx", "Weather radio", "#FFE066" },
        new string[] { "ham", "Ham radio", "#FF7AC6" },
        new string[] { "rail", "Rail & marine", "#C9A27C" },
        new string[] { "sdr", "Tunable receiver", "#DDE3EE" },
        new string[] { "music", "Music", "#3DDC84" },
        new string[] { "news", "News & talk", "#5B9BFF" },
        new string[] { "sports", "Sports", "#FF9F43" },
        new string[] { "faith", "Faith", "#B58CFF" },
        new string[] { "onair", "On air, no stream found", "#8A93A6" }
    };

    static string[] Get(string key)
    {
        foreach (string[] k in all) if (k[0] == key) return k;
        return all[6];
    }

    public static string Label(string key) { return Get(key)[1]; }
    public static string Color(string key) { return Get(key)[2]; }
    public static bool IsLive(string key) { return key == "safety" || key == "air" || key == "wx" || key == "ham" || key == "rail" || key == "sdr"; }

    static bool Has(string text, string pattern) { return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }

    public static string Of(string name, string tags)
    {
        name = name ?? "";
        tags = tags ?? "";
        string both = name + " , " + tags;
        bool musical = Has(tags, @"\b(music|rock|pop|country|jazz|blues|classical|hits|hip ?hop|dance|oldies|[5-9]0s|electronic|metal|folk|soul|reggae|indie|top 40)\b");
        if (Has(both, @"\bnoaa\b|\bweather ?radio\b|\bnwr\b|all hazards")) return "wx";
        if (Has(name, @"\b(police|sheriff|public safety|fire (dept|department|dispatch|rescue)|fire ?/ ?ems|law enforcement|highway patrol|state patrol|(county|city) dispatch|police scanner|ems dispatch)\b") && !Has(name, @"\bthe police\b") && !musical) return "safety";
        if (!musical && Has(tags, @"(^|,)\s*(scanner|police|police scanner|public safety|law enforcement|fire department|ems|emergency services|first responders)\s*(,|$)")) return "safety";
        if (!musical && Has(both, @"\b(atc|air traffic( control)?|liveatc|approach control|airport tower|aviation)\b")) return "air";
        if (!musical && Has(both, @"\b(railroad scanner|rail ?fan|railway scanner|marine vhf|vhf marine|coast guard|maritime radio)\b")) return "rail";
        if (!musical && Has(both, @"\b(ham radio|amateur radio|repeater|echolink|arrl|skywarn)\b")) return "ham";
        if (Has(both, @"\b(sports?|espn|the fan|the ticket|the zone|deportes|football|baseball|nascar)\b")) return "sports";
        if (Has(both, @"\b(christian|gospel|catholic|worship|religio\w*|church|bible|praise|ministr\w+|k-?love|air1|jesus|islam\w*|quran|jewish)\b")) return "faith";
        if (Has(name, @"\b(news|talk|npr)\b") || (!musical && Has(tags, @"\b(news|talk|npr|public radio|politic\w*|conservative|information)\b"))) return "news";
        return "music";
    }
}

class RbItem
{
    public Station St;
    public string Uuid, Codec, State, Tags;
    public double Lat, Lon, Dist;
    public bool Has;
    public string Call = "";   // FCC call sign when known
    public int Approx;      // 0 = real coordinates, 1 = placed in its city, 2 = middle of its state
    public string Cc = "", Admin = "";
    public int Clicks;
}

class GeoHit
{
    public double Lat, Lon;
    public string State = "", Cc = "us", City = "", Name = "";
    public bool IsState;
}

class HttpReply
{
    public int Status = 200;
    public string Type = "application/json; charset=utf-8";
    public byte[] Body = new byte[0];
}

// A tiny loopback web server so the map page (opened in your normal browser) can talk to this app.
// Every request must carry a random per-run token and the right Host header.
class ControlServer
{
    public readonly int Port;
    public readonly string Token;
    TcpListener l;
    Func<string, Dictionary<string, string>, HttpReply> handler;

    public ControlServer(Func<string, Dictionary<string, string>, HttpReply> h)
    {
        handler = h;
        Token = Guid.NewGuid().ToString("N");
        l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        Thread t = new Thread(Loop);
        t.IsBackground = true;
        t.Start();
    }

    void Loop()
    {
        while (true)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); }
            catch { return; }
            TcpClient cc = c;
            Thread t = new Thread(delegate() { Handle(cc); });
            t.IsBackground = true;
            t.Start();
        }
    }

    static void Send(NetworkStream ns, HttpReply r)
    {
        string reason = r.Status == 200 ? "OK" : (r.Status == 403 ? "Forbidden" : (r.Status == 404 ? "Not Found" : "Error"));
        string hdr = "HTTP/1.1 " + r.Status + " " + reason + "\r\nContent-Type: " + r.Type + "\r\nContent-Length: " + r.Body.Length +
            "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] hb = Encoding.ASCII.GetBytes(hdr);
        ns.Write(hb, 0, hb.Length);
        if (r.Body.Length > 0) ns.Write(r.Body, 0, r.Body.Length);
    }

    static HttpReply Plain(int status, string text)
    {
        HttpReply r = new HttpReply();
        r.Status = status;
        r.Type = "text/plain; charset=utf-8";
        r.Body = Encoding.UTF8.GetBytes(text);
        return r;
    }

    void Handle(TcpClient c)
    {
        try
        {
            c.ReceiveTimeout = 5000;
            c.SendTimeout = 60000;
            NetworkStream ns = c.GetStream();
            byte[] rb = new byte[8192];
            int rn = 0;
            while (rn < rb.Length)
            {
                int k = ns.Read(rb, rn, rb.Length - rn);
                if (k <= 0) break;
                rn += k;
                bool end = false;
                for (int i = 3; i < rn; i++) if (rb[i - 3] == 13 && rb[i - 2] == 10 && rb[i - 1] == 13 && rb[i] == 10) { end = true; break; }
                if (end) break;
            }
            string req = Encoding.ASCII.GetString(rb, 0, rn);
            string[] lines = req.Split('\n');
            string[] first = lines[0].Trim().Split(' ');
            if (first.Length < 2 || first[0] != "GET") { Send(ns, Plain(405, "GET only")); return; }
            string host = "";
            foreach (string ln in lines) if (ln.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = ln.Substring(5).Trim();
            if (host != "127.0.0.1:" + Port) { Send(ns, Plain(403, "bad host")); return; }
            string target = first[1];
            string path = target;
            Dictionary<string, string> q = new Dictionary<string, string>();
            int qi = target.IndexOf('?');
            if (qi >= 0)
            {
                path = target.Substring(0, qi);
                foreach (string pair in target.Substring(qi + 1).Split('&'))
                {
                    if (pair.Length == 0) continue;
                    int eq = pair.IndexOf('=');
                    string key = eq < 0 ? pair : pair.Substring(0, eq);
                    string val = eq < 0 ? "" : pair.Substring(eq + 1);
                    try { q[Uri.UnescapeDataString(key.Replace('+', ' '))] = Uri.UnescapeDataString(val.Replace('+', ' ')); } catch { }
                }
            }
            string tok;
            if (!q.TryGetValue("t", out tok) || tok != Token) { Send(ns, Plain(403, "bad token")); return; }
            HttpReply rep = handler(path, q);
            Send(ns, rep);
        }
        catch { }
        finally { try { c.Close(); } catch { } }
    }
}

// Places stations that have no coordinates, using a built-in city list (cities.tsv, from GeoNames).
static class CityDb
{
    class City { public string Name, Cc, Admin; public double Lat, Lon; public int Pop; }

    static Dictionary<string, List<City>> byName;              // "US|college station"
    static Dictionary<string, double[]> centers;               // "US|TX" -> lat sum, lon sum, count
    static readonly object gate = new object();

    static readonly string[] stateList = ("AL:Alabama,AK:Alaska,AZ:Arizona,AR:Arkansas,CA:California,CO:Colorado,CT:Connecticut,DE:Delaware,DC:District of Columbia,FL:Florida,GA:Georgia,HI:Hawaii,ID:Idaho,IL:Illinois,IN:Indiana,IA:Iowa,KS:Kansas,KY:Kentucky,LA:Louisiana,ME:Maine,MD:Maryland,MA:Massachusetts,MI:Michigan,MN:Minnesota,MS:Mississippi,MO:Missouri,MT:Montana,NE:Nebraska,NV:Nevada,NH:New Hampshire,NJ:New Jersey,NM:New Mexico,NY:New York,NC:North Carolina,ND:North Dakota,OH:Ohio,OK:Oklahoma,OR:Oregon,PA:Pennsylvania,RI:Rhode Island,SC:South Carolina,SD:South Dakota,TN:Tennessee,TX:Texas,UT:Utah,VT:Vermont,VA:Virginia,WA:Washington,WV:West Virginia,WI:Wisconsin,WY:Wyoming").Split(',');

    // town names that are also everyday radio words; never guessed from a station's name or tags
    static readonly HashSet<string> stop = new HashSet<string>(("radio classic rock country hits mix star sunny magic fm am kiss sports talk news power energy liberty eagle central hope faith grace joy paradise independence union enterprise mobile best young price story media page home live love day early nice hit oldies pop jazz blues soul gold favorite universal christian spirit music the one max jack wild fox bear wolf surf island park summit friendship harmony").Split(' '));

    static string Norm(string t)
    {
        t = (t ?? "").ToLowerInvariant().Replace(".", "");
        t = Regex.Replace(t, @"[^\p{L}\p{Nd}]+", " ").Trim();
        t = Regex.Replace(t, @"\bsaint\b", "st");
        t = Regex.Replace(t, @"\bft\b", "fort");
        return t;
    }

    public static IEnumerable<string> StateNames() { foreach (string e in stateList) yield return e.Substring(3); }

    public static string StateName(string code)
    {
        foreach (string e in stateList) if (e.StartsWith(code + ":")) return e.Substring(3);
        return code;
    }

    public static string StateCode(string text)
    {
        string t = (text ?? "").Trim();
        foreach (string e in stateList)
        {
            string ab = e.Substring(0, 2);
            if (string.Equals(t, e.Substring(3), StringComparison.OrdinalIgnoreCase) || t == ab) return ab;
        }
        return "";
    }

    static void Load()
    {
        lock (gate)
        {
            if (byName != null) return;
            Dictionary<string, List<City>> names = new Dictionary<string, List<City>>();
            Dictionary<string, double[]> mids = new Dictionary<string, double[]>();
            string f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cities.tsv");
            if (File.Exists(f))
            {
                foreach (string line in File.ReadLines(f, Encoding.UTF8))
                {
                    string[] p = line.Split('\t');
                    if (p.Length < 6) continue;
                    City c = new City();
                    c.Admin = p[1];
                    c.Name = p[2];
                    c.Cc = p[0];
                    if (!double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out c.Lat)) continue;
                    if (!double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out c.Lon)) continue;
                    int.TryParse(p[5], out c.Pop);
                    string key = p[0] + "|" + Norm(p[2]);
                    List<City> l;
                    if (!names.TryGetValue(key, out l)) { l = new List<City>(); names[key] = l; }
                    l.Add(c);
                    double[] m;
                    if (!mids.TryGetValue(p[0] + "|" + p[1], out m)) { m = new double[3]; mids[p[0] + "|" + p[1]] = m; }
                    m[0] += c.Lat; m[1] += c.Lon; m[2] += 1;
                }
            }
            else RadioApp.Log("cities.tsv is missing - stations without coordinates won't be placed");
            centers = mids;
            byName = names;
        }
    }

    // the main town around a point, plus up to two bigger ones further out
    public static List<GeoHit> Towns(double lat, double lon)
    {
        Load();
        List<City> near = new List<City>();
        City closest = null, main = null;
        double cd = 1e9;
        foreach (List<City> l in byName.Values)
            foreach (City c in l)
            {
                if (Math.Abs(c.Lat - lat) > 1.6) continue;
                double d = RadioApp.Miles(lat, lon, c.Lat, c.Lon);
                if (d > 90) continue;
                near.Add(c);
                if (d < cd) { cd = d; closest = c; }
                if (d <= 15 && (main == null || c.Pop > main.Pop)) main = c;
            }
        List<GeoHit> r = new List<GeoHit>();
        if (main == null) main = closest;
        if (main == null) return r;
        List<City> pick = new List<City> { main };
        near.Sort(delegate(City a, City b) { return b.Pop.CompareTo(a.Pop); });
        foreach (City c in near)
        {
            if (pick.Count >= 3) break;
            bool far = true;
            foreach (City q in pick) if (RadioApp.Miles(q.Lat, q.Lon, c.Lat, c.Lon) < 40) far = false;
            if (far) pick.Add(c);
        }
        foreach (City c in pick) r.Add(new GeoHit { Lat = c.Lat, Lon = c.Lon, City = c.Name, State = c.Cc == "US" ? c.Admin : c.Cc, Cc = c.Cc, Name = c.Name });
        return r;
    }

    static City Find(string cc, string admin, string name, int minPop)
    {
        List<City> l;
        if (name.Length < 3 || !byName.TryGetValue(cc + "|" + name, out l)) return null;
        City best = null;
        foreach (City c in l)
        {
            if (admin.Length > 0 && c.Admin != admin) continue;
            if (c.Pop < minPop) continue;
            if (best == null || c.Pop > best.Pop) best = c;
        }
        return best;
    }

    // longest run of words (up to 3) that is a town name
    static City Scan(string cc, string admin, string text, int minPop)
    {
        string[] w = Norm(text).Split(' ');
        for (int n = 3; n >= 1; n--)
        {
            City best = null;
            for (int i = 0; i + n <= w.Length; i++)
            {
                string name = string.Join(" ", w, i, n);
                if (stop.Contains(name)) continue;
                City c = Find(cc, admin, name, minPop);
                if (c != null && (best == null || c.Pop > best.Pop)) best = c;
            }
            if (best != null) return best;
        }
        return null;
    }

    public static void Locate(RbItem it, string iso)
    {
        Load();
        string cc = it.Cc;
        bool us = cc == "US";
        string[] parts = it.State.Split(new char[] { ',', '/', '|', ';', '(', ')', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (us)
        {
            // "Houston TX" (no comma) -> "Houston", "TX"
            List<string> split = new List<string>();
            foreach (string seg in parts)
            {
                Match sm = Regex.Match(seg.Trim(), @"^(.*\S)\s+([A-Z]{2})$");
                if (sm.Success && StateCode(sm.Groups[2].Value).Length > 0) { split.Add(sm.Groups[1].Value); split.Add(sm.Groups[2].Value); }
                else split.Add(seg);
            }
            parts = split.ToArray();
            if (iso.StartsWith("US-") && iso.Length == 5) it.Admin = iso.Substring(3);
            if (it.Admin.Length == 0) foreach (string seg in parts) { string a = StateCode(seg); if (a.Length > 0) { it.Admin = a; break; } }
        }
        if (it.Has) return;

        City hit = null;
        // 1. a town written in the directory's state field ("College Station, TX")
        foreach (string seg in parts)
        {
            if (us && StateCode(seg).Length > 0) continue;
            hit = Find(cc, it.Admin, Norm(seg), 0);
            if (hit != null) break;
        }
        // 2. a town in the station name or tags (bigger towns only, more so when the state is unknown)
        int min = us ? (it.Admin.Length > 0 ? 4000 : 100000) : 50000;
        if (hit == null) hit = Scan(cc, it.Admin, it.St.Name, min);
        if (hit == null) hit = Scan(cc, it.Admin, it.Tags, min);
        if (hit != null)
        {
            it.Lat = hit.Lat; it.Lon = hit.Lon; it.Has = true; it.Approx = 1;
            if (us) it.Admin = hit.Admin;
            return;
        }
        // 3. middle of the state
        double[] m;
        if (us && it.Admin.Length > 0 && centers.TryGetValue("US|" + it.Admin, out m))
        {
            it.Lat = m[0] / m[2]; it.Lon = m[1] / m[2]; it.Has = true; it.Approx = 2;
        }
    }
}

// Counties, airports and weather transmitters (places.tsv)
static class PlaceDb
{
    public class County { public string Fips, State, Name; public double Lat, Lon; }

    static List<County> counties;
    static List<string[]> airports, weather;
    static readonly object gate = new object();

    static double D(string t) { double v; return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0; }

    static void Load()
    {
        lock (gate)
        {
            if (counties != null) return;
            List<County> cs = new List<County>();
            airports = new List<string[]>();
            weather = new List<string[]>();
            string f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "places.tsv");
            if (File.Exists(f))
            {
                foreach (string line in File.ReadLines(f, Encoding.UTF8))
                {
                    string[] p = line.Split('\t');
                    if (p[0] == "C" && p.Length >= 6) cs.Add(new County { Fips = p[1], State = p[2], Name = p[3], Lat = D(p[4]), Lon = D(p[5]) });
                    else if (p[0] == "A" && p.Length >= 6) airports.Add(p);
                    else if (p[0] == "W" && p.Length >= 7) weather.Add(p);
                }
            }
            else RadioApp.Log("places.tsv is missing - county, airport and weather radio lists won't work");
            counties = cs;
        }
    }

    public static List<string[]> Weather { get { Load(); return weather; } }

    public static string[] WeatherByCall(string call)
    {
        Load();
        foreach (string[] w in weather) if (w[1] == call) return w;
        return null;
    }

    static string Key(string n) { return Regex.Replace(Regex.Replace(n.ToLowerInvariant(), @"\b(county|parish|borough)\b", ""), @"[^a-z]", ""); }

    public static County FindCounty(string state, string name)
    {
        Load();
        string k = Key(name);
        foreach (County c in counties) if (c.State == state && Key(c.Name) == k) return c;
        return null;
    }

    public static List<County> NearCounties(double lat, double lon, int max, double miles)
    {
        Load();
        List<KeyValuePair<double, County>> l = new List<KeyValuePair<double, County>>();
        foreach (County c in counties)
        {
            double d = RadioApp.Miles(lat, lon, c.Lat, c.Lon);
            if (d <= miles) l.Add(new KeyValuePair<double, County>(d, c));
        }
        l.Sort(delegate(KeyValuePair<double, County> a, KeyValuePair<double, County> b) { return a.Key.CompareTo(b.Key); });
        List<County> r = new List<County>();
        for (int i = 0; i < l.Count && i < max; i++) r.Add(l[i].Value);
        return r;
    }

    public static List<string[]> NearAirports(double lat, double lon, int max, double miles)
    {
        Load();
        List<KeyValuePair<double, string[]>> l = new List<KeyValuePair<double, string[]>>();
        foreach (string[] a in airports)
        {
            double d = RadioApp.Miles(lat, lon, D(a[4]), D(a[5]));
            if (d <= miles) l.Add(new KeyValuePair<double, string[]>(d, a));
        }
        l.Sort(delegate(KeyValuePair<double, string[]> x, KeyValuePair<double, string[]> y) { return x.Key.CompareTo(y.Key); });
        List<string[]> r = new List<string[]>();
        for (int i = 0; i < l.Count && i < max; i++) r.Add(l[i].Value);
        return r;
    }
}

// Every licensed US AM/FM station with its transmitter location (stations.tsv, from FCC data)
class Lic
{
    public string Call, Base, Band, City, State;
    public double Freq, Lat, Lon;
    public string Label { get { return Call + " " + Freq.ToString(Band == "AM" ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + Band + ", " + City + ", " + State; } }
}

static class FccDb
{
    static List<Lic> all;
    static Dictionary<string, List<Lic>> byBase;
    static readonly object gate = new object();
    // call-sign-shaped words that show up in station names
    static readonly HashSet<string> words = new HashSet<string>("KIDS KIND KING KISS KICK KEYS KNOW KEEP KILL WAVE WEST WILD WIND WITH WORK WORD WOOD WOLF WARM WISH WEB WOW WAR WAY KID WIN WEAR WELL WHAT WHEN WILL WIRE WINE WINGS WALK WALL WANT WAKE WASH KEY KIT WIDE WISE WERE WE WORM WARP KENT KENYA KANSAS WALES KULT KISSIN KPOP KOOL".Split(' '));

    static void Load()
    {
        lock (gate)
        {
            if (all != null) return;
            List<Lic> l = new List<Lic>();
            Dictionary<string, List<Lic>> d = new Dictionary<string, List<Lic>>();
            string f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "stations.tsv");
            if (File.Exists(f))
            {
                foreach (string line in File.ReadLines(f, Encoding.UTF8))
                {
                    string[] p = line.Split('\t');
                    if (p.Length < 7) continue;
                    Lic x = new Lic { Call = p[0], Band = p[1], City = p[3], State = p[4] };
                    if (!double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out x.Freq)) continue;
                    if (!double.TryParse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture, out x.Lat)) continue;
                    if (!double.TryParse(p[6], NumberStyles.Float, CultureInfo.InvariantCulture, out x.Lon)) continue;
                    int dash = x.Call.IndexOf('-');
                    x.Base = dash > 0 ? x.Call.Substring(0, dash) : x.Call;
                    l.Add(x);
                    List<Lic> b;
                    if (!d.TryGetValue(x.Base, out b)) { b = new List<Lic>(); d[x.Base] = b; }
                    b.Add(x);
                }
            }
            else RadioApp.Log("stations.tsv is missing - station locations will be less accurate");
            byBase = d;
            all = l;
        }
    }

    static bool SameFreq(Lic x, string band, double freq) { return x.Band == band && Math.Abs(x.Freq - freq) < 0.051; }

    // the licensed station a name refers to, from its call sign; frequency and state settle ties
    public static Lic FromName(string name, string state)
    {
        Load();
        foreach (Match m in Regex.Matches(name, @"(?<![A-Za-z0-9])([KW][A-Z]{2,3})(-?(?:FM|AM|LP|HD ?\d))?(?![A-Za-z0-9])"))
        {
            string c = m.Groups[1].Value;
            List<Lic> l;
            if (!byBase.TryGetValue(c, out l)) continue;
            if (words.Contains(c) && !m.Groups[2].Success) continue;
            Lic best = null;
            int bestScore = -1;
            foreach (Lic x in l)
            {
                int sc = 0;
                foreach (Match n in Regex.Matches(name, @"\d{2,4}(?:\.\d)?"))
                    if (SameFreq(x, x.Band, double.Parse(n.Value, CultureInfo.InvariantCulture))) { sc += 4; break; }
                if (state.Length > 0 && x.State == state) sc += 2;
                if (Regex.IsMatch(name, @"\b" + x.Band + @"\b") || m.Groups[2].Value.EndsWith(x.Band)) sc += 1;
                if (state.Length > 0 && x.State != state && sc < 4) continue;
                if (sc > bestScore) { best = x; bestScore = sc; }
            }
            if (best != null) return best;
        }
        return null;
    }

    static Lic Nearest(IEnumerable<Lic> l, double lat, double lon, double miles)
    {
        Lic best = null;
        double bd = miles;
        foreach (Lic x in l)
        {
            double d = RadioApp.Miles(lat, lon, x.Lat, x.Lon);
            if (d <= bd) { bd = d; best = x; }
        }
        return best;
    }

    public static Lic ByCall(string call, string band, double freq, double lat, double lon, double miles)
    {
        Load();
        List<Lic> l;
        if (!byBase.TryGetValue(call, out l)) return null;
        List<Lic> same = new List<Lic>();
        foreach (Lic x in l) if (SameFreq(x, band, freq)) same.Add(x);
        return Nearest(same, lat, lon, miles) ?? Nearest(l, lat, lon, miles);
    }

    public static Lic ByFreq(string band, double freq, double lat, double lon, double miles)
    {
        Load();
        List<Lic> same = new List<Lic>();
        foreach (Lic x in all) if (SameFreq(x, band, freq)) same.Add(x);
        return Nearest(same, lat, lon, miles);
    }

    public static List<Lic> Near(double lat, double lon, double miles)
    {
        Load();
        List<Lic> r = new List<Lic>();
        foreach (Lic x in all) if (RadioApp.Miles(lat, lon, x.Lat, x.Lon) <= miles) r.Add(x);
        return r;
    }

    public static bool Matches(Lic x, string band, double freq) { return SameFreq(x, band, freq); }
}

class RadioApp
{
    const string Ua = "Mozilla/5.0 " + AppInfo.Id + "/1.0";
    const long MaxBuf = 600L * 1024 * 1024;
    static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Id);
    static readonly string CfgFile = Path.Combine(DataDir, "settings.txt");

    Application app;
    Window win;
    dynamic wmp;
    DispatcherTimer poll, watchdog;
    TextBlock lblStation, lblSong, lblArtist, lblStatus, lblBehind;
    Image imgArt;
    Button btnPlay, btnFav, btnPin, btnTabFav, btnTabRes, btnBack, btnFwd, btnLive, btnRec, btnClip;
    Slider vol;
    TextBox txtSearch;
    ListBox list;
    WF.NotifyIcon tray;
    bool placeMode;
    Button btnMode, btnMap;
    ControlServer ctrl;
    static readonly Dictionary<string, List<RbItem>> geoCache = new Dictionary<string, List<RbItem>>();
    static readonly string[] rbServers = { "de1.api.radio-browser.info", "de2.api.radio-browser.info", "fi1.api.radio-browser.info", "nl1.api.radio-browser.info", "all.api.radio-browser.info" };
    static int rbIdx;
    const string AllFormats = "mp3,aac,ogg,hls,wma,flash,html";   // TuneIn silently drops stations whose format isn't asked for
    static readonly Dictionary<string, List<RbItem>> localCache = new Dictionary<string, List<RbItem>>();
    static readonly object localGate = new object();
    volatile string failMsg = "";
    int engineTries;
    static readonly Dictionary<string, Station> known = new Dictionary<string, Station>();   // everything the map may ask us to play
    static readonly Dictionary<string, List<RbItem>> liveCache = new Dictionary<string, List<RbItem>>();
    static readonly Dictionary<string, object> liveGates = new Dictionary<string, object> { { "wx", new object() }, { "xiph", new object() }, { "sdr", new object() } };
    static readonly string[] liveSources = { "wx", "xiph", "sdr" };

    List<Station> favs = new List<Station>();
    List<Station> results = new List<Station>();
    bool showingFavs = true;
    Station current;
    StreamBuffer buf;
    bool playing, paused, opened;
    int playToken, artToken, connCounter;
    long connStart, pausedPos, lastPos;
    Stopwatch openedSw = new Stopwatch();
    double volume = 0.7;
    bool topmost = true, seeded;
    double? posLeft, posTop;

    bool recording;
    long recStart;
    DateTime recSince;
    string shownTitle;
    ImageSource logoImg;
    Dictionary<string, ImageSource> artCache = new Dictionary<string, ImageSource>();

    [STAThread]
    static void Main()
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        Application a = new Application();
        new RadioApp().Run(a);
    }

    static SolidColorBrush Br(string hex)
    {
        SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    const string XmlNs = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    static Style ButtonStyle()
    {
        string xaml = "<Style " + XmlNs + " TargetType='Button'>" +
            "<Setter Property='Background' Value='#2A2F3A'/><Setter Property='Foreground' Value='#EDEFF4'/>" +
            "<Setter Property='Padding' Value='10,4'/><Setter Property='BorderThickness' Value='0'/>" +
            "<Setter Property='Cursor' Value='Hand'/>" +
            "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>" +
            "<Border x:Name='b' Background='{TemplateBinding Background}' CornerRadius='6' Padding='{TemplateBinding Padding}'>" +
            "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
            "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'>" +
            "<Setter TargetName='b' Property='Opacity' Value='0.8'/></Trigger></ControlTemplate.Triggers>" +
            "</ControlTemplate></Setter.Value></Setter></Style>";
        return (Style)XamlReader.Parse(xaml);
    }

    static DataTemplate StationTemplate()
    {
        string xaml = "<DataTemplate " + XmlNs + "><DockPanel>" +
            "<Ellipse DockPanel.Dock='Left' Width='9' Height='9' Margin='0,0,10,0' VerticalAlignment='Center' Fill='{Binding Dot}'/>" +
            "<StackPanel><TextBlock Text='{Binding Title}' FontSize='13' TextTrimming='CharacterEllipsis'/>" +
            "<TextBlock Text='{Binding Line2}' FontSize='11' Opacity='0.65' TextTrimming='CharacterEllipsis'/></StackPanel>" +
            "</DockPanel></DataTemplate>";
        return (DataTemplate)XamlReader.Parse(xaml);
    }

    static Style ItemStyle()
    {
        string xaml = "<Style " + XmlNs + " TargetType='ListBoxItem'>" +
            "<Setter Property='Foreground' Value='#EDEFF4'/><Setter Property='Padding' Value='10,7'/>" +
            "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ListBoxItem'>" +
            "<Border x:Name='b' Background='Transparent' Padding='{TemplateBinding Padding}'>" +
            "<ContentPresenter/></Border>" +
            "<ControlTemplate.Triggers>" +
            "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#222836'/></Trigger>" +
            "<Trigger Property='IsSelected' Value='True'><Setter TargetName='b' Property='Background' Value='#2F6FED'/></Trigger>" +
            "</ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter></Style>";
        return (Style)XamlReader.Parse(xaml);
    }

    // ---------- UI ----------

    void Run(Application a)
    {
        app = a;
        LoadConfig();
        CleanupOldBuffers();
        app.Resources.Add(typeof(Button), ButtonStyle());
        app.Resources.Add(typeof(ListBoxItem), ItemStyle());

        Brush bg = Br("#161922"), panel = Br("#1D212C"), fg = Br("#EDEFF4"), dim = Br("#8A93A6"), line = Br("#2A2F3A");

        win = new Window();
        win.Title = AppInfo.Name;
        win.Width = 340;
        win.Height = 560;
        win.WindowStyle = WindowStyle.None;
        win.ResizeMode = ResizeMode.NoResize;
        win.Topmost = topmost;
        win.ShowInTaskbar = false;
        try
        {
            Stream ist = typeof(RadioApp).Assembly.GetManifestResourceStream("app.ico");
            if (ist != null) win.Icon = BitmapFrame.Create(ist, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch (Exception ex) { Log("window icon: " + ex.Message); }
        win.Background = bg;
        win.Foreground = fg;
        win.FontFamily = new FontFamily("Segoe UI");
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        Rect wa = SystemParameters.WorkArea;
        double left = wa.Right - win.Width - 20, top = wa.Bottom - win.Height - 20;
        if (posLeft.HasValue && posTop.HasValue &&
            posLeft.Value > SystemParameters.VirtualScreenLeft - 100 && posLeft.Value < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            posTop.Value > SystemParameters.VirtualScreenTop - 10 && posTop.Value < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            left = posLeft.Value; top = posTop.Value;
        }
        win.Left = left; win.Top = top;

        Grid root = new Grid();
        for (int i = 0; i < 6; i++) root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // header (drag handle)
        Grid head = new Grid { Height = 32, Background = panel };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBlock title = new TextBlock { Text = AppInfo.Name, Foreground = dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        btnDock = HeadBtn("Dock");
        btnDock.ToolTip = "Shrink to a tiny hover dock on the screen edge";
        btnPin = HeadBtn("Pin");
        Button btnMin = HeadBtn("\u2013");
        Button btnClose = HeadBtn("\u2715");
        Grid.SetColumn(btnDock, 1); Grid.SetColumn(btnPin, 2); Grid.SetColumn(btnMin, 3); Grid.SetColumn(btnClose, 4);
        head.Children.Add(title); head.Children.Add(btnDock); head.Children.Add(btnPin); head.Children.Add(btnMin); head.Children.Add(btnClose);
        head.MouseLeftButtonDown += delegate(object o, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) win.DragMove(); };
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        // now playing: art + text
        Grid np = new Grid { Margin = new Thickness(14, 14, 14, 6) };
        np.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        np.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid artBox = new Grid { Width = 92, Height = 92, Background = panel, ClipToBounds = true };
        artBox.Children.Add(new TextBlock { Text = "\u266B", FontSize = 36, Foreground = line, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        imgArt = new Image { Stretch = Stretch.UniformToFill };
        artBox.Children.Add(imgArt);
        StackPanel tx = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(tx, 1);
        lblSong = new TextBlock { Text = "", FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxHeight = 40 };
        lblArtist = new TextBlock { Text = "", FontSize = 13, Foreground = fg, TextTrimming = TextTrimming.CharacterEllipsis };
        lblStation = new TextBlock { Text = "No station", FontSize = 12, Foreground = dim, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
        lblStatus = new TextBlock { Text = "", Foreground = dim, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        tx.Children.Add(lblSong); tx.Children.Add(lblArtist); tx.Children.Add(lblStation); tx.Children.Add(lblStatus);
        np.Children.Add(artBox); np.Children.Add(tx);
        Grid.SetRow(np, 1);
        root.Children.Add(np);

        // controls
        Grid ctl = new Grid { Margin = new Thickness(14, 6, 14, 6) };
        ctl.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ctl.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ctl.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        btnPlay = new Button { Content = "\u25B6", Width = 48, Height = 36, FontSize = 14, Background = Br("#2F6FED"), ToolTip = "Play / pause" };
        vol = new Slider { Minimum = 0, Maximum = 1, Value = volume, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 14, 0), ToolTip = "Volume" };
        btnFav = new Button { Content = "\u2606", Width = 40, Height = 36, FontSize = 18, ToolTip = "Add / remove favorite" };
        Grid.SetColumn(vol, 1); Grid.SetColumn(btnFav, 2);
        ctl.Children.Add(btnPlay); ctl.Children.Add(vol); ctl.Children.Add(btnFav);
        Grid.SetRow(ctl, 2);
        root.Children.Add(ctl);

        // transport: rewind / forward / live / record
        Grid tr = new Grid { Margin = new Thickness(14, 0, 14, 8) };
        for (int i = 0; i < 3; i++) tr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Thickness pad = new Thickness(8, 4, 8, 4);
        btnBack = new Button { Content = "-30s", Padding = pad, ToolTip = "Rewind 30 seconds (Shift-click: 5 minutes)" };
        btnFwd = new Button { Content = "+30s", Padding = pad, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Forward 30 seconds (Shift-click: 5 minutes)" };
        btnLive = new Button { Content = "LIVE", Padding = pad, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Jump back to the live broadcast" };
        lblBehind = new TextBlock { Text = "", Foreground = dim, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        btnRec = new Button { Content = "REC", Padding = pad, ToolTip = "Record from now until you press it again (saved to Music\\Come and Stream It)" };
        btnClip = new Button { Content = "Save 5m", Padding = pad, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Save the last 5 minutes to Music\\Come and Stream It" };
        Grid.SetColumn(btnFwd, 1); Grid.SetColumn(btnLive, 2); Grid.SetColumn(lblBehind, 3); Grid.SetColumn(btnRec, 4); Grid.SetColumn(btnClip, 5);
        tr.Children.Add(btnBack); tr.Children.Add(btnFwd); tr.Children.Add(btnLive); tr.Children.Add(lblBehind); tr.Children.Add(btnRec); tr.Children.Add(btnClip);
        Grid.SetRow(tr, 3);
        root.Children.Add(tr);

        // search
        Grid sr = new Grid { Margin = new Thickness(14, 0, 14, 8) };
        sr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        txtSearch = new TextBox { Background = panel, Foreground = fg, CaretBrush = fg, BorderBrush = line, Padding = new Thickness(6, 6, 6, 6), FontSize = 13, ToolTip = "Search TuneIn, or paste a tunein.com station link / station id (like s26809) / stream URL, then press Enter" };
        Button btnGo = new Button { Content = "Search", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 0, 12, 0) };
        Grid.SetColumn(btnGo, 1);
        sr.Children.Add(txtSearch); sr.Children.Add(btnGo);
        Grid.SetRow(sr, 4);
        root.Children.Add(sr);

        // tabs
        Grid tabs = new Grid { Margin = new Thickness(14, 0, 14, 6) };
        tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        StackPanel tabsL = new StackPanel { Orientation = Orientation.Horizontal };
        btnTabFav = new Button { Content = "Favorites", Padding = new Thickness(12, 4, 12, 4) };
        btnTabRes = new Button { Content = "Results", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        tabsL.Children.Add(btnTabFav); tabsL.Children.Add(btnTabRes);
        StackPanel tabsR = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(tabsR, 1);
        btnMode = new Button { Content = "By name", Padding = new Thickness(10, 4, 10, 4), ToolTip = "Switch the search box between station names and places (city, state or ZIP)" };
        btnMap = new Button { Content = "Map", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Open the radio map in your browser" };
        tabsR.Children.Add(btnMode); tabsR.Children.Add(btnMap);
        tabs.Children.Add(tabsL); tabs.Children.Add(tabsR);
        Grid.SetRow(tabs, 5);
        root.Children.Add(tabs);

        // list
        list = new ListBox { Background = panel, BorderThickness = new Thickness(0), Foreground = fg, ItemTemplate = StationTemplate() };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        Grid.SetRow(list, 6);
        root.Children.Add(list);

        win.Content = new Border { BorderBrush = line, BorderThickness = new Thickness(1), Child = root };

        // events
        btnClose.Click += delegate { app.Shutdown(); };
        btnDock.Click += delegate { SetDockMode(true); };
        btnMin.Click += delegate { win.Hide(); };
        btnPin.Click += delegate { topmost = !topmost; win.Topmost = topmost; UpdatePin(); };
        btnPlay.Click += delegate { TogglePlay(); };
        btnFav.Click += delegate { ToggleFav(); };
        btnBack.Click += delegate { Skip(Keyboard.Modifiers == ModifierKeys.Shift ? -300 : -30); };
        btnFwd.Click += delegate { Skip(Keyboard.Modifiers == ModifierKeys.Shift ? 300 : 30); };
        btnLive.Click += delegate { GoLive(); };
        btnRec.Click += delegate { ToggleRec(); };
        btnClip.Click += delegate { SaveClip(); };
        btnGo.Click += delegate { DoSearch(); };
        txtSearch.KeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Enter) DoSearch(); };
        btnTabFav.Click += delegate { ShowTab(true); };
        btnTabRes.Click += delegate { ShowTab(false); };
        btnMode.Click += delegate
        {
            placeMode = !placeMode;
            btnMode.Content = placeMode ? "By place" : "By name";
            SetStatus(placeMode ? "Type a city, state or ZIP and press Enter" : "Type a station name or call letters and press Enter");
        };
        btnMap.Click += delegate { OpenMap(); };
        vol.ValueChanged += delegate { volume = vol.Value; SetVol(); if (dockVol != null && Math.Abs(dockVol.Value - volume) > 0.0001) dockVol.Value = volume; };
        list.MouseDoubleClick += delegate { PlaySelected(); };
        list.KeyDown += delegate(object o, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) PlaySelected();
            else if (e.Key == Key.Delete && showingFavs) RemoveSelectedFav();
        };

        // media: the Windows Media Player engine, used headless (no window, no extra processes)
        try
        {
            Type wt = Type.GetTypeFromProgID("WMPlayer.OCX.7");
            if (wt == null) wt = Type.GetTypeFromProgID("WMPlayer.OCX");
            wmp = Activator.CreateInstance(wt);
            wmp.settings.autoStart = true;
            try { wmp.network.bufferingTime = 2000; } catch { }
            SetVol();
            Log("Windows Media Player engine ready");
        }
        catch (Exception ex)
        {
            wmp = null;
            Log("engine init failed: " + ex.Message);
        }
        poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        poll.Tick += delegate { Poll(); };
        poll.Start();

        watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
        watchdog.Tick += delegate
        {
            watchdog.Stop();
            if (playing && !opened) Fail(buf != null && buf.LastError.Length > 0 ? buf.LastError : "no response from the stream");
        };

        BuildTray();
        UpdatePin();
        UpdateFav();
        ShowTab(true);
        if (wmp == null) SetStatus("Windows Media Player component not found");
        else if (favs.Count == 0) SetStatus("Search for a station above");
        if (current != null) lblStation.Text = current.Name;
        BuildDock();
        win.Loaded += delegate { if (dockMode) SetDockMode(true); };

        app.Exit += delegate
        {
            try { SaveConfig(); } catch { }
            try { ShutdownSession(); } catch { }
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
        };
        app.Run(win);
    }

    Button HeadBtn(string text)
    {
        return new Button { Content = text, Background = Brushes.Transparent, Foreground = Br("#8A93A6"), MinWidth = 34, Height = 32, FontSize = 12, Padding = new Thickness(8, 0, 8, 0) };
    }

    void BuildTray()
    {
        tray = new WF.NotifyIcon();
        tray.Icon = MakeIcon();
        tray.Text = AppInfo.Name;
        WF.ContextMenuStrip menu = new WF.ContextMenuStrip();
        menu.Items.Add("Show / hide", null, delegate(object o, EventArgs e) { ToggleWindow(); });
        menu.Items.Add("Mini dock on / off", null, delegate(object o, EventArgs e) { SetDockMode(!dockMode); });
        menu.Items.Add("Play / pause", null, delegate(object o, EventArgs e) { TogglePlay(); });
        menu.Items.Add("Stop", null, delegate(object o, EventArgs e) { FullStop(); });
        menu.Items.Add("Quit", null, delegate(object o, EventArgs e) { app.Shutdown(); });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += delegate(object o, WF.MouseEventArgs e) { if (e.Button == WF.MouseButtons.Left) ToggleWindow(); };
        tray.Visible = true;
    }

    static SD.Icon MakeIcon()
    {
        try
        {
            using (Stream st = typeof(RadioApp).Assembly.GetManifestResourceStream("app.ico"))
                if (st != null) return new SD.Icon(st, WF.SystemInformation.SmallIconSize);
        }
        catch (Exception ex) { Log("icon: " + ex.Message); }
        using (SD.Bitmap bmp = new SD.Bitmap(32, 32))
        using (SD.Graphics g = SD.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(SD.Color.Transparent);
            using (SD.SolidBrush b = new SD.SolidBrush(SD.Color.FromArgb(47, 111, 237))) g.FillEllipse(b, 1, 1, 30, 30);
            g.FillPolygon(SD.Brushes.White, new SD.Point[] { new SD.Point(12, 9), new SD.Point(12, 23), new SD.Point(24, 16) });
            return SD.Icon.FromHandle(bmp.GetHicon());
        }
    }

    void ToggleWindow()
    {
        if (dockMode) { SetDockMode(false); return; }
        if (win.IsVisible) win.Hide();
        else { win.Show(); win.Activate(); }
    }

    void SetStatus(string t) { lblStatus.Text = t; }

    void UpdatePin() { btnPin.Foreground = topmost ? Br("#2F6FED") : Br("#8A93A6"); btnPin.ToolTip = topmost ? "Always on top: on" : "Always on top: off"; }

    bool IsFav(Station s) { if (s == null) return false; foreach (Station f in favs) if (f.Id == s.Id) return true; return false; }

    void UpdateFav()
    {
        bool f = IsFav(current);
        btnFav.Content = f ? "\u2605" : "\u2606";
        btnFav.Foreground = f ? Br("#F5C542") : Br("#EDEFF4");
    }

    void ShowTab(bool favTab)
    {
        showingFavs = favTab;
        btnTabFav.Background = favTab ? Br("#2F6FED") : Br("#2A2F3A");
        btnTabRes.Background = favTab ? Br("#2A2F3A") : Br("#2F6FED");
        RefreshList();
    }

    void RefreshList()
    {
        list.ItemsSource = null;
        list.ItemsSource = new List<Station>(showingFavs ? favs : results);
    }

    void SetPlayGlyph(bool isPlaying)
    {
        string g = isPlaying ? "\u275A\u275A" : "\u25B6";
        btnPlay.Content = g;
        if (dockPlay != null) dockPlay.Content = g;
        Brush strip = Br(isPlaying ? "#3DDC84" : "#4B5568");
        if (stripA != null) { stripA.Background = strip; stripB.Background = strip; }
    }

    // ---------- mini dock: a thin strip on a screen edge that slides out on hover ----------

    const double DockW = 224, DockH = 58, Sliver = 6;
    Window dock;
    Button dockPlay, dockOpen, btnDock;
    Slider dockVol;
    TextBlock dockLbl;
    Border stripA, stripB;
    ColumnDefinition dockColA, dockColB;
    DispatcherTimer dockHide;
    bool dockMode, dockOut;
    string dockSide = "R";
    double dockEdge = double.NaN, dockTopPos = double.NaN;

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    double Scale()
    {
        try
        {
            PresentationSource ps = PresentationSource.FromVisual(win);
            if (ps != null && ps.CompositionTarget != null) return ps.CompositionTarget.TransformToDevice.M11;
        }
        catch { }
        return 1.0;
    }

    Rect WorkAreaAt(double xDip, double yDip)
    {
        double k = Scale();
        WF.Screen sc = WF.Screen.FromPoint(new SD.Point((int)(xDip * k), (int)(yDip * k)));
        SD.Rectangle r = sc.WorkingArea;
        return new Rect(r.Left / k, r.Top / k, r.Width / k, r.Height / k);
    }

    void BuildDock()
    {
        Brush bg = Br("#161922"), line = Br("#2A2F3A"), dim = Br("#8A93A6");
        dock = new Window();
        dock.Title = AppInfo.Name + " dock";
        dock.WindowStyle = WindowStyle.None;
        dock.ResizeMode = ResizeMode.NoResize;
        dock.Topmost = true;
        dock.ShowInTaskbar = false;
        dock.ShowActivated = false;
        dock.Width = DockW;
        dock.Height = DockH;
        dock.Background = bg;
        dock.FontFamily = new FontFamily("Segoe UI");
        dock.WindowStartupLocation = WindowStartupLocation.Manual;
        dock.SourceInitialized += delegate
        {
            // never take keyboard focus from the app you're working in, and stay out of Alt+Tab
            IntPtr h = new System.Windows.Interop.WindowInteropHelper(dock).Handle;
            int ex = GetWindowLong(h, -20);
            SetWindowLong(h, -20, ex | 0x08000000 | 0x00000080);
        };

        Grid outer = new Grid();
        dockColA = new ColumnDefinition { Width = new GridLength(Sliver) };
        dockColB = new ColumnDefinition { Width = new GridLength(0) };
        outer.ColumnDefinitions.Add(dockColA);
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outer.ColumnDefinitions.Add(dockColB);
        stripA = new Border { Background = Br("#4B5568") };
        stripB = new Border { Background = Br("#4B5568") };
        Grid.SetColumn(stripB, 2);

        Border content = new Border { Background = bg, BorderBrush = line, BorderThickness = new Thickness(0, 1, 0, 1), Padding = new Thickness(10, 6, 10, 6) };
        Grid.SetColumn(content, 1);
        Grid cg = new Grid();
        cg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dockLbl = new TextBlock { Text = current != null ? current.Name : "No station", Foreground = dim, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 4) };
        Grid row = new Grid();
        Grid.SetRow(row, 1);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dockPlay = new Button { Content = "\u25B6", Width = 34, Height = 26, FontSize = 12, Background = Br("#2F6FED"), ToolTip = "Play / pause" };
        dockVol = new Slider { Minimum = 0, Maximum = 1, Value = volume, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Volume (mouse wheel works too)" };
        dockOpen = new Button { Content = "\u2922", Width = 28, Height = 26, FontSize = 14, ToolTip = "Open the full player" };
        Grid.SetColumn(dockVol, 1);
        Grid.SetColumn(dockOpen, 2);
        row.Children.Add(dockPlay); row.Children.Add(dockVol); row.Children.Add(dockOpen);
        cg.Children.Add(dockLbl); cg.Children.Add(row);
        content.Child = cg;
        outer.Children.Add(stripA); outer.Children.Add(content); outer.Children.Add(stripB);
        dock.Content = outer;

        dockPlay.Click += delegate { TogglePlay(); };
        dockOpen.Click += delegate { SetDockMode(false); };
        dockVol.ValueChanged += delegate { if (Math.Abs(vol.Value - dockVol.Value) > 0.0001) vol.Value = dockVol.Value; };
        dock.PreviewMouseWheel += delegate(object o, MouseWheelEventArgs e)
        {
            vol.Value = Math.Max(0, Math.Min(1, vol.Value + (e.Delta > 0 ? 0.05 : -0.05)));
            e.Handled = true;
        };

        dockHide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        dockHide.Tick += delegate
        {
            dockHide.Stop();
            if (dock.IsMouseOver || dockVol.IsMouseCaptureWithin) { dockHide.Start(); return; }
            SlideDock(false);
        };
        dock.MouseEnter += delegate { dockHide.Stop(); SlideDock(true); };
        dock.MouseLeave += delegate { dockHide.Stop(); dockHide.Start(); };

        // drag the dock by its background to move it; it snaps to the nearest screen edge
        content.MouseLeftButtonDown += delegate(object o, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            dockHide.Stop();
            dock.BeginAnimation(Window.LeftProperty, null);
            try { dock.DragMove(); } catch { }
            SnapDock();
        };
        ApplyDockSide();
    }

    void ApplyDockSide()
    {
        dockColA.Width = new GridLength(dockSide == "R" ? Sliver : 0);
        dockColB.Width = new GridLength(dockSide == "L" ? Sliver : 0);
    }

    void EnsureDockPos()
    {
        bool ok = !double.IsNaN(dockEdge) && !double.IsNaN(dockTopPos);
        if (ok)
        {
            Rect wa = WorkAreaAt(dockSide == "R" ? dockEdge - 20 : dockEdge + 20, dockTopPos + DockH / 2);
            double edge = dockSide == "R" ? wa.Right : wa.Left;
            if (Math.Abs(edge - dockEdge) > 2) ok = false;
        }
        if (ok) return;
        double k = Scale();
        SD.Rectangle pr = WF.Screen.PrimaryScreen.WorkingArea;
        Rect p = new Rect(pr.Left / k, pr.Top / k, pr.Width / k, pr.Height / k);
        dockSide = "R";
        dockEdge = p.Right;
        dockTopPos = p.Top + p.Height / 2 - DockH / 2;
        ApplyDockSide();
    }

    double DockLeft(bool slidOut)
    {
        if (dockSide == "R") return slidOut ? dockEdge - DockW : dockEdge - Sliver;
        return slidOut ? dockEdge : dockEdge - (DockW - Sliver);
    }

    void PlaceDock(bool animate)
    {
        double target = DockLeft(dockOut);
        dock.Top = dockTopPos;
        if (!animate || !dock.IsVisible)
        {
            dock.BeginAnimation(Window.LeftProperty, null);
            dock.Left = target;
            return;
        }
        DoubleAnimation an = new DoubleAnimation(target, TimeSpan.FromMilliseconds(140));
        an.Completed += delegate
        {
            if (Math.Abs(target - DockLeft(dockOut)) > 0.5) return;
            dock.BeginAnimation(Window.LeftProperty, null);
            dock.Left = target;
        };
        dock.BeginAnimation(Window.LeftProperty, an);
    }

    void SlideDock(bool slidOut)
    {
        if (!dockMode || slidOut == dockOut) return;
        dockOut = slidOut;
        PlaceDock(true);
    }

    void SnapDock()
    {
        double cx = dock.Left + DockW / 2, cy = dock.Top + DockH / 2;
        Rect wa = WorkAreaAt(cx, cy);
        dockSide = cx < wa.Left + wa.Width / 2 ? "L" : "R";
        dockEdge = dockSide == "L" ? wa.Left : wa.Right;
        dockTopPos = Math.Max(wa.Top, Math.Min(wa.Bottom - DockH, dock.Top));
        ApplyDockSide();
        dockOut = true;
        PlaceDock(true);
        try { SaveConfig(); } catch { }
    }

    void SetDockMode(bool on)
    {
        dockMode = on;
        if (on)
        {
            if (win.IsVisible) { posLeft = win.Left; posTop = win.Top; }
            EnsureDockPos();
            ApplyDockSide();
            dockOut = false;
            dock.Top = dockTopPos;
            dock.Left = DockLeft(false);
            if (!dock.IsVisible) dock.Show();
            SetPlayGlyph(playing && !paused);
            win.Hide();
        }
        else
        {
            dockHide.Stop();
            dock.Hide();
            win.Show();
            win.Activate();
        }
        try { SaveConfig(); } catch { }
    }

    // ---------- playback ----------

    static readonly Brush Green = Br("#3DDC84"), Amber = Br("#F5A623"), RecRed = Br("#C0392B"), IdleBtn = Br("#2A2F3A");

    void PlaySelected()
    {
        Station s = list.SelectedItem as Station;
        if (s != null) Play(s);
    }

    void TogglePlay()
    {
        if (playing && !paused) { Pause(); return; }
        if (playing && paused) { Resume(); return; }
        if (current != null) { Play(current); return; }
        Station s = list.SelectedItem as Station;
        if (s == null && favs.Count > 0) s = favs[0];
        if (s != null) Play(s);
    }

    void OpenPage(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); SetStatus("Opened in your browser"); }
        catch (Exception ex) { SetStatus("Couldn't open the page: " + ex.Message); }
    }

    void Play(Station s)
    {
        if (s.Id.StartsWith("web:")) { OpenPage(s.Id.Substring(4)); return; }
        failMsg = "";
        engineTries = 0;
        playToken++;
        int token = playToken;
        ShutdownSession();
        current = s;
        playing = true;
        paused = false;
        shownTitle = null;
        lblStation.Text = s.Name;
        lblSong.Text = "";
        lblArtist.Text = "";
        lblBehind.Text = "";
        if (dockLbl != null) dockLbl.Text = s.Name;
        logoImg = null;
        imgArt.Source = null;
        artToken++;
        tray.Text = s.Name.Length > 60 ? s.Name.Substring(0, 60) : s.Name;
        SetPlayGlyph(true);
        SetStatus("Finding stream\u2026");
        UpdateFav();
        try { SaveConfig(); } catch { }

        string id = s.Id;
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<string> urls = null;
            int kbps = 0;
            string logo = null;
            string err = null;
            try { urls = ResolveStreams(s, out kbps, out logo); }
            catch (Exception ex) { err = ex.Message; }
            byte[] logoBytes = null;
            if (logo != null)
            {
                try { logoBytes = Download(logo); }
                catch (Exception ex2) { Log("logo failed: " + ex2.Message); }
            }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (token != playToken) return;
                if (logoBytes != null)
                {
                    logoImg = Decode(logoBytes);
                    if (imgArt.Source == null) imgArt.Source = logoImg;
                }
                if (urls == null || urls.Count == 0) { Fail(err ?? "no playable stream"); return; }
                buf = new StreamBuffer(urls, kbps);
                watchdog.Stop();
                watchdog.Start();
                OpenAt(0);
            }));
        });
    }

    long LivePos()
    {
        if (buf == null) return 0;
        return Math.Max(0, buf.Length - (long)(buf.ByteRate * 1.5));
    }

    void OpenAt(long pos)
    {
        if (buf == null) return;
        if (wmp == null) { Fail("Windows Media Player component not found"); return; }
        long live = LivePos();
        if (pos > live) pos = live;
        if (pos < 0) pos = 0;
        connStart = pos;
        lastPos = pos;
        opened = false;
        paused = false;
        posLogged = false;
        openedSw.Reset();
        SetStatus("Connecting\u2026");
        try
        {
            connCounter++;
            ClearEngineErrors();
            wmp.URL = buf.LocalUrl + "?pos=" + pos + "&c=" + connCounter;
            SetVol();
            wmp.controls.play();
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    bool posLogged;

    long AudioPos()
    {
        if (buf == null) return 0;
        double cp = 0;
        try { cp = (double)wmp.controls.currentPosition; } catch { }
        double sw = openedSw.IsRunning ? openedSw.Elapsed.TotalSeconds : 0;
        if (!posLogged && sw > 4) { posLogged = true; Log("position check: player=" + cp.ToString("0.0") + "s clock=" + sw.ToString("0.0") + "s rate=" + ((int)buf.ByteRate) + " B/s"); }
        if (cp < 0.01) cp = sw;
        long p = connStart + (long)(cp * buf.ByteRate);
        return Math.Min(p, buf.Length);
    }

    void Pause()
    {
        if (!playing || paused || buf == null) return;
        pausedPos = opened ? AudioPos() : lastPos;
        paused = true;
        StopEngine();
        SetPlayGlyph(false);
        SetStatus("Paused \u2013 the stream keeps buffering");
    }

    void Resume()
    {
        if (!playing || !paused) return;
        SetPlayGlyph(true);
        OpenAt(pausedPos);
    }

    void Skip(double seconds)
    {
        if (!playing || buf == null) return;
        long basePos = paused ? pausedPos : (opened ? AudioPos() : lastPos);
        long target = basePos + (long)(seconds * buf.ByteRate);
        if (target < 0) target = 0;
        long live = LivePos();
        if (target >= live - (long)(buf.ByteRate * 3)) target = live;
        if (paused) { pausedPos = target; return; }
        OpenAt(target);
    }

    void GoLive()
    {
        if (!playing || buf == null) return;
        SetPlayGlyph(true);
        OpenAt(LivePos());
    }

    void SetVol()
    {
        try { if (wmp != null) wmp.settings.volume = (int)Math.Round(volume * 100); } catch { }
    }

    // Media Player keeps old errors queued; without this the next station gets blamed for the last one's failure
    void ClearEngineErrors()
    {
        try { if (wmp != null) wmp.error.clearErrorQueue(); } catch { }
    }

    void StopEngine()
    {
        opened = false;
        openedSw.Reset();
        try { if (wmp != null) { wmp.controls.stop(); wmp.URL = ""; } } catch { }
    }

    void ShutdownSession()
    {
        if (watchdog != null) watchdog.Stop();
        FinishRecordingSync();
        StopEngine();
        if (buf != null) { buf.Dispose(); buf = null; }
        playing = false;
        paused = false;
    }

    void FullStop()
    {
        ShutdownSession();
        SetPlayGlyph(false);
        SetStatus("Stopped");
        lblBehind.Text = "";
    }

    void Fail(string why)
    {
        ShutdownSession();
        SetPlayGlyph(false);
        lblBehind.Text = "";
        Log("FAIL: " + why);
        failMsg = why;
        SetStatus("Couldn't play: " + why);
    }

    void Poll()
    {
        if (wmp == null) return;
        if (!playing) { ClearEngineErrors(); return; }
        if (buf != null)
        {
            if (buf.Length > MaxBuf && !recording && current != null) { Log("buffer cap reached, restarting"); Play(current); return; }
            if (!buf.EverConnected && buf.Failures >= 3) { Fail(buf.LastError); return; }
        }
        UpdateNowPlaying();
        UpdateBehind();
        UpdateRecLabel();
        if (paused) return;
        int ps;
        string st = "";
        try { ps = (int)wmp.playState; st = (string)wmp.status; } catch { return; }
        try
        {
            if ((int)wmp.error.errorCount > 0)
            {
                string d = (string)wmp.error.item(0).errorDescription;
                wmp.error.clearErrorQueue();
                if (engineTries < 3 && buf != null)
                {
                    engineTries++;
                    Log("player error, retry " + engineTries + ": " + d);
                    OpenAt(lastPos);
                    return;
                }
                Fail(d);
                return;
            }
        }
        catch { }
        if (ps == 3)
        {
            if (!opened) { opened = true; engineTries = 0; openedSw.Reset(); openedSw.Start(); watchdog.Stop(); Log("playing"); }
            lastPos = AudioPos();
            string q = buf != null && buf.RateMeasured ? " \u00B7 " + (int)Math.Round(buf.ByteRate * 8 / 1000) + " kbps " + buf.Ext.ToUpperInvariant() : "";
            SetStatus("Playing" + q);
        }
        else if (ps == 8 || (ps == 1 && opened))
        {
            Log("player stopped, reconnecting");
            OpenAt(lastPos);
        }
        else if (ps == 6 || ps == 7 || ps == 9 || ps == 11)
        {
            SetStatus(st.Length > 0 ? st : "Connecting\u2026");
        }
    }

    // ---------- now playing, artwork ----------

    void UpdateNowPlaying()
    {
        if (buf == null) return;
        string t = buf.TitleAt(paused ? pausedPos : lastPos);
        if (t == null || t == shownTitle) return;
        shownTitle = t;
        string artist = "", title = t;
        int i = t.IndexOf(" - ", StringComparison.Ordinal);
        if (i > 0) { artist = t.Substring(0, i).Trim(); title = t.Substring(i + 3).Trim(); }
        lblSong.Text = title;
        lblSong.ToolTip = t;
        lblArtist.Text = artist;
        if (dockLbl != null) dockLbl.Text = artist.Length > 0 ? artist + " \u2013 " + title : title;
        if (artist.Length > 0) LookupArt(artist, title);
        else { artToken++; imgArt.Source = logoImg; }
    }

    void LookupArt(string artist, string title)
    {
        string key = (artist + "|" + title).ToLowerInvariant();
        int token = ++artToken;
        ImageSource cached;
        if (artCache.TryGetValue(key, out cached)) { imgArt.Source = cached ?? logoImg; return; }
        imgArt.Source = logoImg;
        ThreadPool.QueueUserWorkItem(delegate
        {
            byte[] bytes = null;
            try
            {
                string u = FindArtUrl(artist, title);
                if (u != null) bytes = Download(u);
            }
            catch (Exception ex) { Log("art lookup failed: " + ex.Message); }
            win.Dispatcher.BeginInvoke(new Action(delegate
            {
                ImageSource img = bytes != null ? Decode(bytes) : null;
                artCache[key] = img;
                if (token == artToken) imgArt.Source = img ?? logoImg;
            }));
        });
    }

    static string Norm(string s)
    {
        StringBuilder sb = new StringBuilder();
        foreach (char c in s.ToLowerInvariant()) if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    static string FindArtUrl(string artist, string title)
    {
        WebResult r = Fetch("https://itunes.apple.com/search?media=music&entity=song&limit=5&term=" + Uri.EscapeDataString(artist + " " + title));
        if (r.Text == null) return null;
        JavaScriptSerializer ser = new JavaScriptSerializer();
        Dictionary<string, object> root = ser.DeserializeObject(r.Text) as Dictionary<string, object>;
        if (root == null || !root.ContainsKey("results")) return null;
        IEnumerable en = root["results"] as IEnumerable;
        if (en == null) return null;
        string na = Norm(artist);
        foreach (object o in en)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) continue;
            string ra = Norm(Str(d, "artistName"));
            string art = Str(d, "artworkUrl100");
            if (art.Length == 0 || ra.Length == 0 || na.Length == 0) continue;
            if (ra.Contains(na) || na.Contains(ra)) return art.Replace("100x100bb", "300x300bb");
        }
        return null;
    }

    static ImageSource Decode(byte[] b)
    {
        try
        {
            BitmapImage bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 200;
            bi.StreamSource = new MemoryStream(b);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    static byte[] Download(string url)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = Ua;
        req.Timeout = 8000;
        req.ReadWriteTimeout = 8000;
        using (HttpWebResponse r = (HttpWebResponse)req.GetResponse())
        using (Stream st = r.GetResponseStream())
        using (MemoryStream ms = new MemoryStream())
        {
            byte[] b = new byte[16384];
            int n;
            while (ms.Length < 3 * 1024 * 1024 && (n = st.Read(b, 0, b.Length)) > 0) ms.Write(b, 0, n);
            return ms.ToArray();
        }
    }

    void UpdateBehind()
    {
        if (buf == null) { lblBehind.Text = ""; return; }
        long pos = paused ? pausedPos : lastPos;
        double behind = (buf.Length - pos) / Math.Max(1.0, buf.ByteRate);
        if (behind < 7) { lblBehind.Text = "\u25CF LIVE"; lblBehind.Foreground = Green; }
        else
        {
            int s = (int)behind;
            lblBehind.Text = "-" + (s / 60) + ":" + (s % 60).ToString("00");
            lblBehind.Foreground = Amber;
        }
    }

    // ---------- recording ----------

    void UpdateRecLabel()
    {
        if (recording)
        {
            TimeSpan t = DateTime.Now - recSince;
            btnRec.Content = "STOP " + (int)t.TotalMinutes + ":" + t.Seconds.ToString("00");
            btnRec.Background = RecRed;
        }
        else
        {
            btnRec.Content = "REC";
            btnRec.Background = IdleBtn;
        }
    }

    static string SafeName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, ' ');
        s = s.Trim();
        return s.Length == 0 ? "radio" : s;
    }

    static string MakeDest(string station, string kind, string ext)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), AppInfo.Name);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, SafeName(station) + " " + DateTime.Now.ToString("yyyy-MM-dd HHmm") + (kind == "clip" ? " clip" : "") + "." + ext);
    }

    void ToggleRec()
    {
        if (buf == null || !playing) { SetStatus("Start a station first"); return; }
        if (!recording)
        {
            recording = true;
            recStart = buf.Length;
            recSince = DateTime.Now;
            SetStatus("Recording\u2026");
        }
        else
        {
            recording = false;
            SaveRange(buf, recStart, buf.Length, "recording");
        }
        UpdateRecLabel();
    }

    void SaveClip()
    {
        if (buf == null || !playing) { SetStatus("Start a station first"); return; }
        long end = buf.Length;
        SaveRange(buf, Math.Max(0, end - (long)(300 * buf.ByteRate)), end, "clip");
    }

    void SaveRange(StreamBuffer b, long start, long end, string kind)
    {
        if (end - start < 2000) { SetStatus("Nothing to save yet"); return; }
        string station = current != null ? current.Name : "radio";
        string dest;
        try { dest = MakeDest(station, kind, b.Ext); }
        catch (Exception ex) { SetStatus("Can't create the Music folder: " + ex.Message); return; }
        SetStatus("Saving\u2026");
        ThreadPool.QueueUserWorkItem(delegate
        {
            string msg;
            try { b.SaveRange(start, end, dest); msg = "Saved: " + Path.GetFileName(dest); Log("saved " + dest); }
            catch (Exception ex) { msg = "Save failed: " + ex.Message; Log(msg); }
            win.Dispatcher.BeginInvoke(new Action(delegate { SetStatus(msg); }));
        });
    }

    void FinishRecordingSync()
    {
        if (!recording) return;
        recording = false;
        if (buf == null) return;
        try
        {
            string dest = MakeDest(current != null ? current.Name : "radio", "recording", buf.Ext);
            buf.SaveRange(recStart, buf.Length, dest);
            Log("saved " + dest);
        }
        catch (Exception ex) { Log("auto-save of recording failed: " + ex.Message); }
    }

    static void CleanupOldBuffers()
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), AppInfo.Id);
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.GetFiles(dir, "buf-*.bin"))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    // ---------- favorites ----------

    void ToggleFav()
    {
        if (current == null) return;
        Station existing = null;
        foreach (Station f in favs) if (f.Id == current.Id) existing = f;
        if (existing != null) favs.Remove(existing); else favs.Add(current);
        UpdateFav();
        if (showingFavs) RefreshList();
        try { SaveConfig(); } catch { }
    }

    void RemoveSelectedFav()
    {
        Station s = list.SelectedItem as Station;
        if (s == null) return;
        favs.Remove(s);
        UpdateFav();
        RefreshList();
        try { SaveConfig(); } catch { }
    }

    // ---------- TuneIn API (unofficial OPML endpoints) ----------

    internal static void Log(string m)
    {
        try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "log.txt"), DateTime.Now.ToString("HH:mm:ss ") + m + "\r\n"); } catch { }
    }

    static WebResult Fetch(string url)
    {
        return Fetch(url, 2 * 1024 * 1024);
    }

    static WebResult Fetch(string url, long maxBytes)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = Ua;
        req.Timeout = 10000;
        req.ReadWriteTimeout = 10000;
        req.AllowAutoRedirect = true;
        WebResult r = new WebResult();
        HttpWebResponse resp = null;
        try
        {
            try { resp = (HttpWebResponse)req.GetResponse(); }
            catch (WebException ex)
            {
                if (ex.Status == WebExceptionStatus.ServerProtocolViolation) { r.IsAudio = true; r.FinalUrl = url; return r; }
                throw;
            }
            r.FinalUrl = resp.ResponseUri.AbsoluteUri;
            string ct = (resp.ContentType ?? "").ToLowerInvariant();
            bool playlist = ct.Contains("mpegurl") || ct.Contains("scpls");
            if (!playlist && (ct.StartsWith("audio/") || ct.Contains("ogg") || ct.Contains("aacp")))
            {
                r.IsAudio = true;
                req.Abort();
                return r;
            }
            using (Stream st = resp.GetResponseStream())
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] b = new byte[16384];
                int n;
                while (ms.Length < maxBytes && (n = st.Read(b, 0, b.Length)) > 0) ms.Write(b, 0, n);
                r.Text = Encoding.UTF8.GetString(ms.ToArray());
            }
            return r;
        }
        finally { if (resp != null) resp.Close(); }
    }

    static void Expand(string u, List<string> res)
    {
        u = u.Trim();
        if (!u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        string lu = u.ToLowerInvariant();
        if (lu.Contains(".m3u8") || lu.Contains(".asx")) return; // HLS / ASX not handled
        if (lu.Contains(".pls") || lu.Contains(".m3u"))
        {
            try
            {
                WebResult p = Fetch(u);
                if (p.IsAudio) { res.Add(p.FinalUrl); return; }
                if (p.Text == null) return;
                foreach (string pl in p.Text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string l = pl.Trim();
                    int eq = l.IndexOf('=');
                    if (lu.Contains(".pls"))
                    {
                        if (l.StartsWith("File", StringComparison.OrdinalIgnoreCase) && eq > 0)
                        {
                            string v = l.Substring(eq + 1).Trim();
                            if (v.StartsWith("http", StringComparison.OrdinalIgnoreCase)) res.Add(v);
                        }
                    }
                    else if (l.StartsWith("http", StringComparison.OrdinalIgnoreCase)) res.Add(l);
                }
            }
            catch (Exception ex) { Log("playlist fetch failed: " + ex.Message); }
            return;
        }
        res.Add(u);
    }

    static void CollectUrls(object node, List<string> raw, ref int kbps)
    {
        Dictionary<string, object> d = node as Dictionary<string, object>;
        if (d != null)
        {
            string u = Str(d, "url");
            string mt = Str(d, "media_type").ToLowerInvariant();
            if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !mt.Contains("hls"))
            {
                raw.Add(u);
                if (kbps == 0) { int b; int.TryParse(Str(d, "bitrate"), out b); kbps = b; }
            }
            foreach (KeyValuePair<string, object> kv in d)
                if (kv.Value is IEnumerable || kv.Value is Dictionary<string, object>) CollectUrls(kv.Value, raw, ref kbps);
            return;
        }
        IEnumerable en = node as IEnumerable;
        if (en != null && !(node is string)) foreach (object o in en) CollectUrls(o, raw, ref kbps);
    }

    static string FindFirst(object node, string key)
    {
        Dictionary<string, object> d = node as Dictionary<string, object>;
        if (d != null)
        {
            string v = Str(d, key);
            if (v.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return v;
            foreach (KeyValuePair<string, object> kv in d)
            {
                string r = FindFirst(kv.Value, key);
                if (r != null) return r;
            }
            return null;
        }
        IEnumerable en = node as IEnumerable;
        if (en != null && !(node is string))
            foreach (object o in en)
            {
                string r2 = FindFirst(o, key);
                if (r2 != null) return r2;
            }
        return null;
    }

    static List<string> ResolveStreams(Station st, out int kbps, out string logo)
    {
        kbps = 0;
        logo = null;
        int kb = 0;
        string id = st.Id;
        List<string> res = new List<string>();
        if (id.StartsWith("url:")) { Expand(id.Substring(4), res); Log("custom stream -> " + res.Count + " url(s)"); return res; }
        if (id.StartsWith("rb:"))
        {
            // direct station stream from the Radio Browser directory
            try
            {
                string txt = RbGet("url/" + Uri.EscapeDataString(id.Substring(3)));
                JavaScriptSerializer rs = new JavaScriptSerializer();
                Dictionary<string, object> rd = rs.DeserializeObject(txt) as Dictionary<string, object>;
                if (rd != null) Expand(Str(rd, "url"), res);
            }
            catch (Exception ex) { Log("radio-browser url lookup failed: " + ex.Message); }
            if (res.Count == 0 && !string.IsNullOrEmpty(st.Url)) Expand(st.Url, res);
            kbps = st.Kbps;
            logo = string.IsNullOrEmpty(st.Logo) ? null : st.Logo;
            Log("resolved " + id + " -> " + res.Count + " url(s), direct");
            return res;
        }

        // 1) JSON form of Tune.ashx
        try
        {
            WebResult j = Fetch("https://opml.radiotime.com/Tune.ashx?render=json&formats=mp3,aac&id=" + Uri.EscapeDataString(id));
            if (j.Text != null)
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                List<string> raw = new List<string>();
                CollectUrls(ser.DeserializeObject(j.Text), raw, ref kb);
                foreach (string u in raw) Expand(u, res);
            }
        }
        catch (Exception ex) { Log("tune json failed: " + ex.Message); }

        // 2) plain-text form as a fallback
        if (res.Count == 0)
        {
            try
            {
                WebResult t = Fetch("https://opml.radiotime.com/Tune.ashx?id=" + Uri.EscapeDataString(id) + "&formats=mp3,aac");
                if (t.IsAudio) res.Add(t.FinalUrl);
                else if (t.Text != null)
                    foreach (string line in t.Text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) Expand(line, res);
            }
            catch (Exception ex) { Log("tune plain failed: " + ex.Message); }
        }

        // station logo for the artwork box
        if (Regex.IsMatch(id, @"^s\d+$"))
        {
            try
            {
                WebResult d = Fetch("https://opml.radiotime.com/Describe.ashx?c=nowplaying&render=json&id=" + id);
                if (d.Text != null)
                {
                    JavaScriptSerializer ser2 = new JavaScriptSerializer();
                    object root = ser2.DeserializeObject(d.Text);
                    logo = FindFirst(root, "logo") ?? FindFirst(root, "image");
                }
            }
            catch (Exception ex) { Log("logo lookup failed: " + ex.Message); }
        }
        if (string.IsNullOrEmpty(logo)) logo = null;
        kbps = kb;
        Log("resolved " + id + " -> " + res.Count + " url(s), " + kb + " kbps");
        return res;
    }

    void DoSearch()
    {
        string q = txtSearch.Text.Trim();
        if (q.Length == 0) { ShowTab(true); return; }
        // a TuneIn station page link (tunein.com/radio/...-s12345/) or a bare station id (s12345)
        Match tm = Regex.Match(q, @"tunein\.com/radio/(.*?)-?(s\d+)", RegexOptions.IgnoreCase);
        if (tm.Success || Regex.IsMatch(q, @"^s\d+$", RegexOptions.IgnoreCase))
        {
            string sid = tm.Success ? tm.Groups[2].Value.ToLowerInvariant() : q.ToLowerInvariant();
            string nm = tm.Success && tm.Groups[1].Value.Length > 0 ? tm.Groups[1].Value.Replace('-', ' ') : "TuneIn " + sid;
            Play(new Station { Id = sid, Name = nm, Sub = "" });
            return;
        }
        if (q.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || q.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            string host = q;
            try { host = new Uri(q).Host; } catch { }
            Play(new Station { Id = "url:" + q, Name = host, Sub = "custom stream" });
            return;
        }
        if (placeMode) PlaceSearch(q); else NameSearch(q);
    }

    void ShowResults(List<Station> found, string msg)
    {
        win.Dispatcher.BeginInvoke(new Action(delegate
        {
            results = found;
            ShowTab(false);
            SetStatus(found.Count == 0 ? (msg ?? "No stations found") : found.Count + " stations \u2013 double-click to play");
        }));
    }

    void NameSearch(string q)
    {
        SetStatus("Searching\u2026");
        ThreadPool.QueueUserWorkItem(delegate
        {
            string msg;
            List<Station> found = FindByName(q, out msg);
            ShowResults(found, msg);
        });
    }

    static List<Station> FindByName(string q, out string msg)
    {
        List<Station> found = new List<Station>(), tune = new List<Station>();
        msg = null;
        try
        {
            tune = SearchStations(q, true);
            if (tune.Count == 0) tune = SearchStations(q, false);
            foreach (Station x in tune) { x.Type = Kinds.Of(x.Name, x.Sub); x.Sub = "TuneIn" + (x.Sub.Length > 0 ? " \u00B7 " + x.Sub : ""); }
        }
        catch (Exception ex) { Log("tunein search failed: " + ex.Message); msg = "Search failed: " + ex.Message; }
        for (int i = 0; i < tune.Count && i < 10; i++) found.Add(tune[i]);
        try
        {
            foreach (RbItem it in RbSearch("name=" + Uri.EscapeDataString(q) + "&order=clickcount&reverse=true&limit=40"))
            {
                it.St.Sub = Fmt(it);
                found.Add(it.St);
            }
        }
        catch (Exception ex2) { Log("direct directory search failed: " + ex2.Message); if (msg == null) msg = "Search failed: " + ex2.Message; }
        for (int i = 10; i < tune.Count; i++) found.Add(tune[i]);
        foreach (Station x in found) Remember(x);
        return found;
    }

    static string Fmt(RbItem it)
    {
        string f = it.Codec + (it.St.Kbps > 0 ? " " + it.St.Kbps + "k" : "");
        string loc = it.State.Length > 0 ? it.State + " \u00B7 " : "";
        return loc + f.Trim();
    }

    internal static double Miles(double lat1, double lon1, double lat2, double lon2)
    {
        double dLat = (lat2 - lat1) * Math.PI / 180, dLon = (lon2 - lon1) * Math.PI / 180;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 3958.8 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    void PlaceSearch(string q)
    {
        SetStatus("Finding place\u2026");
        ThreadPool.QueueUserWorkItem(delegate
        {
            List<Station> found = new List<Station>();
            string msg = null;
            try
            {
                GeoHit g = Geocode(q);
                if (g == null) msg = "Couldn't find that place";
                else
                {
                    string cc = g.Cc.ToUpperInvariant();
                    string admin = cc == "US" ? CityDb.StateCode(g.State) : "";
                    List<RbItem> near = new List<RbItem>();
                    List<RbItem> wide = new List<RbItem>();   // same state, exact town unknown
                    List<RbItem> pool = new List<RbItem>(LoadCountry(cc));
                    if (!g.IsState)
                    {
                        List<string> replaced = new List<string>();
                        List<RbItem> loc = LocalAround(g.Lat, g.Lon, replaced);
                        HashSet<string> gone = new HashSet<string>(replaced);
                        pool.RemoveAll(delegate(RbItem x) { return gone.Contains(x.St.Id); });
                        foreach (RbItem x in loc) if (x.St.Type != "onair") pool.Add(x);
                    }
                    pool.AddRange(LoadAllLive());
                    foreach (RbItem it in pool)
                    {
                        bool sameState = admin.Length > 0 && it.Admin == admin;
                        if (g.IsState)
                        {
                            if (sameState) near.Add(it);
                            continue;
                        }
                        if (it.Has && it.Approx < 2)
                        {
                            it.Dist = Miles(g.Lat, g.Lon, it.Lat, it.Lon);
                            if (it.Dist <= 100) near.Add(it);
                        }
                        else if (sameState) wide.Add(it);
                    }
                    if (!g.IsState && cc == "US") found.AddRange(NearLinks(g.Lat, g.Lon));
                    near.Sort(delegate(RbItem x, RbItem y)
                    {
                        bool lx = Kinds.IsLive(x.St.Type), ly = Kinds.IsLive(y.St.Type);
                        if (lx != ly) return lx ? -1 : 1;
                        if (g.IsState) return y.Clicks.CompareTo(x.Clicks);
                        int c = x.Dist.CompareTo(y.Dist);
                        return c != 0 ? c : y.Clicks.CompareTo(x.Clicks);
                    });
                    int shownNear = Math.Min(near.Count, 300);
                    for (int i = 0; i < shownNear; i++)
                    {
                        RbItem it = near[i];
                        string f = (it.Codec + (it.St.Kbps > 0 ? " " + it.St.Kbps + "k" : "")).Trim();
                        it.St.Sub = g.IsState ? Fmt(it) : (it.Approx == 1 ? "~" : "") + Math.Round(it.Dist) + " mi \u00B7 " + (it.State.Length > 0 ? it.State + " \u00B7 " : "") + f;
                        found.Add(it.St);
                    }
                    for (int i = 0; i < wide.Count && i < 100; i++)
                    {
                        RbItem it = wide[i];
                        it.St.Sub = it.Admin + ", town unknown \u00B7 " + (it.Codec + (it.St.Kbps > 0 ? " " + it.St.Kbps + "k" : "")).Trim();
                        found.Add(it.St);
                    }
                    if (found.Count == 0) msg = "No direct streams listed near " + g.Name;
                    Log("place search '" + q + "' -> " + g.Name + " (" + g.State + "), " + near.Count + " nearby, " + wide.Count + " state only");
                }
            }
            catch (Exception ex) { msg = "Place search failed: " + ex.Message; Log(msg); }
            ShowResults(found, msg);
        });
    }

    static List<RbItem> LoadCountry(string cc)
    {
        List<RbItem> items;
        lock (geoCache)
        {
            if (geoCache.TryGetValue(cc, out items)) return items;
            items = RbSearch("countrycode=" + cc + "&order=clickcount&reverse=true&limit=30000");
            if (items.Count > 0) geoCache[cc] = items;
            int exact = 0, city = 0, state = 0;
            foreach (RbItem it in items) if (it.Has) { if (it.Approx == 0) exact++; else if (it.Approx == 1) city++; else state++; }
            Log("loaded " + items.Count + " stations for " + cc + ": " + exact + " with coordinates, " + city + " placed by city, " + state + " by state, " + (items.Count - exact - city - state) + " unknown");
            return items;
        }
    }

    // ---------- stations around a town: TuneIn's local list + FCC license data ----------

    static List<RbItem> LoadLocal(GeoHit town)
    {
        string key = town.Lat.ToString("0.00", CultureInfo.InvariantCulture) + "," + town.Lon.ToString("0.00", CultureInfo.InvariantCulture);
        lock (localGate)
        {
            List<RbItem> l;
            if (localCache.TryGetValue(key, out l)) return l;
            l = new List<RbItem>();
            WebResult r = Fetch("https://opml.radiotime.com/Browse.ashx?c=local&render=json&formats=" + AllFormats + "&latlon=" + key);
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            Dictionary<string, object> root = ser.DeserializeObject(r.Text ?? "{}") as Dictionary<string, object>;
            Dictionary<string, bool> seen = new Dictionary<string, bool>();
            object body;
            if (root != null && root.TryGetValue("body", out body)) AddLocal(body, "", town, seen, l);
            int streams = l.Count;
            if (town.Cc == "US")
            {
                // everything else that is licensed here but that neither directory has a stream for
                Dictionary<string, bool> have = new Dictionary<string, bool>();
                foreach (RbItem it in l) if (it.Call.Length > 0) have[it.Call] = true;
                try { foreach (RbItem it in LoadCountry("US")) if (it.Call.Length > 0) have[it.Call] = true; } catch { }
                foreach (Lic x in FccDb.Near(town.Lat, town.Lon, 45))
                {
                    if (have.ContainsKey(x.Base)) continue;
                    string q = x.Call + " " + x.Freq.ToString(x.Band == "AM" ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + x.Band + " " + x.City + " " + x.State + " listen live";
                    RbItem it = NewLive("web:https://www.google.com/search?q=" + Uri.EscapeDataString(q), x.Call, "onair", x.Label);
                    it.St.Sub = x.Label;
                    it.Lat = x.Lat; it.Lon = x.Lon; it.Has = true; it.Call = x.Base; it.Admin = x.State; it.Cc = "US";
                    it.Codec = "searches the web";
                    l.Add(it);
                }
            }
            foreach (RbItem it in l) Remember(it.St);
            if (streams > 0) localCache[key] = l;
            Log("local stations for " + town.City + " " + town.State + ": " + streams + " from TuneIn, " + (l.Count - streams) + " licensed with no stream found");
            return l;
        }
    }

    static void AddLocal(object node, string band, GeoHit town, Dictionary<string, bool> seen, List<RbItem> acc)
    {
        Dictionary<string, object> d = node as Dictionary<string, object>;
        if (d == null)
        {
            IEnumerable en = node as IEnumerable;
            if (en != null && !(node is string)) foreach (object o in en) AddLocal(o, band, town, seen, acc);
            return;
        }
        string text = Str(d, "text").Trim(), gid = Str(d, "guide_id");
        if (d.ContainsKey("children"))
        {
            AddLocal(d["children"], text == "AM" || text == "FM" ? text : "", town, seen, acc);
            return;
        }
        if (!Regex.IsMatch(gid, @"^s\d+$") || Str(d, "item") != "station" || Str(d, "key") == "unavailable" || seen.ContainsKey(gid)) return;
        seen[gid] = true;
        // "1150 | The Zone (Sports Talk & News)", "95.1 HD4 | KZNE - KNDE-HD4 (Sports Talk & News)"
        Match m = Regex.Match(text, @"^(?:(\d+(?:\.\d+)?)(?:\s*HD ?(\d))?\s*\|\s*)?(.*?)(?:\s*\(([^()]*)\))?$");
        string name = m.Groups[3].Value.Trim(), genre = m.Groups[4].Value, hd = m.Groups[2].Value;
        if (name.Length == 0) name = text;
        double freq = 0;
        if (m.Groups[1].Success) double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out freq);
        string id = PlayId(gid, Str(d, "formats"));
        RbItem it = NewLive(id, name, Kinds.Of(name, genre), "");
        it.St.Url = "";
        it.Cc = town.Cc;
        it.Clicks = 100000;   // ahead of the community directory's entries
        double kb = Num(d, "bitrate");
        it.St.Kbps = double.IsNaN(kb) || id.StartsWith("web:") ? 0 : (int)kb;
        string f = "," + Str(d, "formats") + ",";
        it.Codec = id.StartsWith("web:") ? "plays on tunein.com" : (f.Contains("mp3") ? "MP3" : "AAC");

        Lic lic = null;
        if (town.Cc == "US")
        {
            Match c = Regex.Match(name, @"(?<![A-Za-z0-9])([KW][A-Z]{2,3})(?![A-Za-z0-9])");
            if (c.Success) lic = FccDb.ByCall(c.Groups[1].Value, band, freq, town.Lat, town.Lon, 120);
            else if (freq > 0) lic = FccDb.ByFreq(band, freq, town.Lat, town.Lon, band == "AM" ? 75 : 45);
        }
        string where = town.City + ", " + town.State;
        string dial = freq > 0 ? m.Groups[1].Value + " " + (hd.Length > 0 ? "HD" + hd : band) : "Internet station";
        bool exact = lic != null && freq > 0 && FccDb.Matches(lic, band, freq);
        if (exact)
        {
            it.Lat = lic.Lat; it.Lon = lic.Lon;
            where = lic.City + ", " + lic.State;
            dial = lic.Call + " " + dial;
            if (hd.Length == 0) it.Call = lic.Base;
        }
        else if (lic != null && Miles(town.Lat, town.Lon, lic.Lat, lic.Lon) <= 25) { it.Lat = lic.Lat; it.Lon = lic.Lon; it.Approx = 1; }   // a repeater of a nearby station
        else { it.Lat = town.Lat; it.Lon = town.Lon; it.Approx = 1; }
        it.Has = true;
        it.Admin = town.State;
        it.State = dial + ", " + where;
        it.St.Sub = it.State;
        acc.Add(it);
    }

    // local stations for a point, and the directory entries they replace
    static List<RbItem> LocalAround(double lat, double lon, List<string> replaced)
    {
        List<RbItem> res = new List<RbItem>();
        Dictionary<string, bool> ids = new Dictionary<string, bool>(), playable = new Dictionary<string, bool>();
        foreach (GeoHit t in CityDb.Towns(lat, lon))
        {
            try
            {
                foreach (RbItem it in LoadLocal(t))
                {
                    if (ids.ContainsKey(it.St.Id)) continue;
                    ids[it.St.Id] = true;
                    res.Add(it);
                    if (it.Call.Length > 0 && !it.St.Id.StartsWith("web:")) playable[it.Call] = true;
                }
            }
            catch (Exception ex) { Log("local stations for " + t.City + " failed: " + ex.Message); }
        }
        List<RbItem> us = null;
        lock (geoCache) geoCache.TryGetValue("US", out us);
        if (us != null)
        {
            Dictionary<string, bool> direct = new Dictionary<string, bool>();
            foreach (RbItem it in us)
            {
                if (it.Call.Length == 0 || Miles(lat, lon, it.Lat, it.Lon) > 150) continue;
                if (playable.ContainsKey(it.Call)) replaced.Add(it.St.Id); else direct[it.Call] = true;
            }
            // the directory has a direct stream where TuneIn only has a web player: keep the direct one
            res.RemoveAll(delegate(RbItem it) { return it.St.Id.StartsWith("web:https://tunein") && it.Call.Length > 0 && direct.ContainsKey(it.Call); });
        }
        return res;
    }

    // ---------- live radio traffic ----------

    static void Remember(Station st) { lock (known) known[st.Id] = st; }

    // Broadcastify and LiveATC don't allow other players to use their audio, so those open on their own site.
    static string OfficialPage(string url)
    {
        string u = url.ToLowerInvariant();
        if (u.Contains("broadcastify"))
        {
            Match m = Regex.Match(url, @"/(\d+)(\.mp3)?(\?.*)?$");
            return m.Success ? "https://www.broadcastify.com/listen/feed/" + m.Groups[1].Value : "https://www.broadcastify.com/listen/";
        }
        if (u.Contains("liveatc.net")) return "https://www.liveatc.net/";
        return null;
    }

    static RbItem NewLive(string id, string name, string type, string state)
    {
        RbItem it = new RbItem();
        it.Uuid = id;
        it.Codec = "";
        it.State = state ?? "";
        it.Tags = "";
        it.St = new Station { Id = id, Name = name, Type = type, Url = id.StartsWith("url:") ? id.Substring(4) : "" };
        return it;
    }

    static string Html(string t) { return Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(t ?? "", "<[^>]*>", " ")), @"\s+", " ").Trim(); }

    static List<RbItem> LoadLive(string src)
    {
        lock (liveGates[src])
        {
            List<RbItem> l;
            lock (liveCache) if (liveCache.TryGetValue(src, out l)) return l;
            if (src == "wx") l = LoadWeather();
            else if (src == "xiph") l = LoadIcecast();
            else l = LoadReceivers();
            foreach (RbItem it in l) Remember(it.St);
            if (l.Count > 0) lock (liveCache) liveCache[src] = l;
            int placed = 0;
            foreach (RbItem it in l) if (it.Has) placed++;
            Log("live source " + src + ": " + l.Count + " entries, " + placed + " on the map");
            return l;
        }
    }

    static List<RbItem> LoadAllLive()
    {
        List<RbItem> all = new List<RbItem>();
        List<Thread> ts = new List<Thread>();
        foreach (string src in liveSources)
        {
            string s = src;
            Thread t = new Thread(delegate()
            {
                try { List<RbItem> l = LoadLive(s); lock (all) all.AddRange(l); }
                catch (Exception ex) { Log("live source " + s + " failed: " + ex.Message); }
            });
            t.IsBackground = true;
            t.Start();
            ts.Add(t);
        }
        DateTime end = DateTime.UtcNow.AddSeconds(15);
        foreach (Thread t in ts)
        {
            double left = (end - DateTime.UtcNow).TotalMilliseconds;
            if (left > 0) t.Join((int)left);
        }
        lock (all) return new List<RbItem>(all);
    }

    // NOAA weather radio: live list from weatherusa.net, with the built-in list (places.tsv) as a backup
    static List<RbItem> LoadWeather()
    {
        List<RbItem> res = new List<RbItem>();
        Dictionary<string, bool> seen = new Dictionary<string, bool>();
        try
        {
            WebResult r = Fetch("https://www.weatherusa.net/radio");
            foreach (Match tr in Regex.Matches(r.Text ?? "", @"<tr\b.*?</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                string st = "", city = "", call = "", url = "";
                foreach (Match td in Regex.Matches(tr.Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                {
                    string c = Html(td.Groups[1].Value);
                    if (st.Length == 0 && Regex.IsMatch(c, "^[A-Z]{2}$")) st = c;
                    else if (st.Length > 0 && city.Length == 0) city = c;
                    else if (call.Length == 0 && Regex.IsMatch(c, @"^[KW][A-Z]{1,2}\d{2,4}$")) call = c;
                }
                foreach (Match a in Regex.Matches(tr.Value, "href\\s*=\\s*[\"']([^\"']+)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                    if (Html(a.Groups[2].Value).StartsWith("Listen", StringComparison.OrdinalIgnoreCase)) url = WebUtility.HtmlDecode(a.Groups[1].Value);
                if (call.Length > 0 && url.StartsWith("http")) AddWeather(res, seen, call, st, city, url);
            }
        }
        catch (Exception ex) { Log("weather radio list: " + ex.Message); }
        int live = res.Count;
        foreach (string[] w in PlaceDb.Weather) AddWeather(res, seen, w[1], w[2], w[3], w[6]);
        Log("weather radio: " + live + " from the live list, " + (res.Count - live) + " from the built-in list");
        return res;
    }

    static void AddWeather(List<RbItem> res, Dictionary<string, bool> seen, string call, string st, string city, string url)
    {
        if (seen.ContainsKey(call) || url.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)) return;   // Ogg isn't playable here
        seen[call] = true;
        RbItem it = NewLive("url:" + url, city + " Weather Radio " + call, "wx", city + ", " + st);
        it.Cc = "US";
        it.Codec = "NOAA";
        string[] w = PlaceDb.WeatherByCall(call);
        double la, lo;
        if (w != null && double.TryParse(w[4], NumberStyles.Float, CultureInfo.InvariantCulture, out la) && double.TryParse(w[5], NumberStyles.Float, CultureInfo.InvariantCulture, out lo))
        {
            it.Lat = la; it.Lon = lo; it.Has = true; it.Approx = 1; it.Admin = st;
        }
        else CityDb.Locate(it, "US-" + st);
        res.Add(it);
    }

    // Icecast public directory: people streaming their own scanners, ham repeaters and so on
    static List<RbItem> LoadIcecast()
    {
        List<RbItem> res = new List<RbItem>();
        Dictionary<string, bool> seen = new Dictionary<string, bool>();
        string[][] genres = {
            new string[] { "scanner", "safety" }, new string[] { "police", "safety" }, new string[] { "ham", "ham" }, new string[] { "amateur", "ham" },
            new string[] { "aviation", "air" }, new string[] { "atc", "air" }, new string[] { "railroad", "rail" }, new string[] { "marine", "rail" },
            new string[] { "noaa", "wx" }, new string[] { "NOAA", "wx" }
        };
        int errors = 0;
        string lastErr = "";
        foreach (string[] g in genres)
        {
            string html;
            try { html = Fetch("https://dir.xiph.org/genres/" + g[0]).Text ?? ""; }
            catch (Exception ex) { errors++; lastErr = ex.Message; continue; }
            int from = 0;
            foreach (Match a in Regex.Matches(html, "<a\\b[^>]*href\\s*=\\s*[\"'](https?://[^\"']+)[\"'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                if (!Html(a.Groups[2].Value).StartsWith("Play", StringComparison.OrdinalIgnoreCase)) continue;
                string chunk = html.Substring(from, a.Index - from);
                from = a.Index + a.Length;
                string url = WebUtility.HtmlDecode(a.Groups[1].Value);
                MatchCollection hs = Regex.Matches(chunk, @"<h[1-6]\b[^>]*>(.*?)</h[1-6]>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (hs.Count == 0 || seen.ContainsKey(url) || url.EndsWith(".ogg") || url.EndsWith(".opus")) continue;
                // the first heading after the previous card's end is the name when each card has one Play link
                Match h = hs[hs.Count - 1];
                for (int i = hs.Count - 1; i >= 0; i--) { h = hs[i]; if (!Html(h.Groups[1].Value).StartsWith("On Air", StringComparison.OrdinalIgnoreCase)) break; }
                string name = Html(h.Groups[1].Value);
                string about = Html(chunk.Substring(h.Index + h.Length));
                if (name.Length == 0) continue;
                string k = Kinds.Of(name + " " + about, "");
                if (!Kinds.IsLive(k)) k = g[1];
                seen[url] = true;
                if (url.Contains("weatherusa.net/NWR/") || url.Contains("weatherusa.net:80/NWR/")) continue;   // already in the weather list
                RbItem it = NewLive("url:" + url, name, k, "");
                it.Cc = "US";
                it.Codec = "Icecast";
                it.Tags = about.Length > 200 ? about.Substring(0, 200) : about;
                Match sm = Regex.Match(name + " , " + it.Tags, @"\b([A-Z][A-Za-z.]+(?: [A-Z][A-Za-z.]+)?),? ([A-Z]{2})\b");
                foreach (string ab in CityDb.StateNames()) if ((name + " " + it.Tags).IndexOf(ab, StringComparison.OrdinalIgnoreCase) >= 0) { it.Admin = CityDb.StateCode(ab); break; }
                if (it.Admin.Length == 0 && sm.Success) it.Admin = CityDb.StateCode(sm.Groups[2].Value);
                if (it.Admin.Length > 0) { CityDb.Locate(it, "US-" + it.Admin); it.State = it.Admin; }
                res.Add(it);
            }
        }
        if (errors == genres.Length) throw new Exception(lastErr);
        return res;
    }

    // Public receivers you tune yourself in the browser (KiwiSDR network, worldwide)
    static List<RbItem> LoadReceivers()
    {
        List<Dictionary<string, string>> found = new List<Dictionary<string, string>>();
        string err = "";
        foreach (string src in new string[] { "http://kiwisdr.com/public/", "http://rx.linkfanel.net/kiwisdr_com.js" })
        {
            string txt;
            try { txt = Fetch(src, 20L * 1024 * 1024).Text ?? ""; }
            catch (Exception ex) { err = ex.Message; Log("receivers " + src + ": " + ex.Message); continue; }
            string[] parts = txt.Split(new string[] { "class='cl-info'", "class=\"cl-info\"" }, StringSplitOptions.None);
            for (int i = 1; i < parts.Length; i++)
            {
                Dictionary<string, string> d = new Dictionary<string, string>();
                foreach (Match m in Regex.Matches(parts[i], @"<!-- (\w+)=(.*?) -->")) d[m.Groups[1].Value] = WebUtility.HtmlDecode(m.Groups[2].Value);
                Match u = Regex.Match(parts[i], "href\\s*=\\s*[\"']?(https?://[^\"' >]+)", RegexOptions.IgnoreCase);
                if (u.Success) { d["url"] = WebUtility.HtmlDecode(u.Groups[1].Value); found.Add(d); }
            }
            if (found.Count == 0)
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                foreach (Match o in Regex.Matches(txt, "\\{(?:[^{}\"]|\"(?:[^\"\\\\]|\\\\.)*\")*\\}"))
                {
                    Dictionary<string, object> raw = null;
                    try { raw = ser.DeserializeObject(Regex.Replace(o.Value, @",\s*\}$", "}")) as Dictionary<string, object>; } catch { }
                    if (raw == null) continue;
                    Dictionary<string, string> d = new Dictionary<string, string>();
                    foreach (string k in raw.Keys) d[k] = Str(raw, k);
                    if (d.ContainsKey("url")) found.Add(d);
                }
            }
            if (found.Count > 0) break;
        }
        if (found.Count == 0 && err.Length > 0) throw new Exception(err);
        List<RbItem> res = new List<RbItem>();
        foreach (Dictionary<string, string> d in found)
        {
            string off, status, gps, name, loc, us, mx;
            d.TryGetValue("offline", out off); d.TryGetValue("status", out status); d.TryGetValue("gps", out gps);
            d.TryGetValue("name", out name); d.TryGetValue("loc", out loc); d.TryGetValue("users", out us); d.TryGetValue("users_max", out mx);
            if (off == "yes" || status == "offline" || status == "inactive" || !d["url"].StartsWith("http")) continue;
            RbItem it = NewLive("web:" + d["url"], Html(name ?? "Receiver"), "sdr", Html(loc ?? ""));
            if (it.St.Name.Length > 90) it.St.Name = it.St.Name.Substring(0, 90);
            it.Codec = us != null && mx != null ? us + " of " + mx + " slots in use" : "KiwiSDR";
            Match c = Regex.Match(gps ?? "", @"(-?\d+(?:\.\d+)?)[^\d-]+(-?\d+(?:\.\d+)?)");
            double la, lo;
            if (c.Success && double.TryParse(c.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out la) && double.TryParse(c.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out lo)
                && Math.Abs(la) <= 90 && Math.Abs(lo) <= 180 && (la != 0 || lo != 0)) { it.Lat = la; it.Lon = lo; it.Has = true; }
            res.Add(it);
        }
        return res;
    }

    // Pages on Broadcastify and LiveATC for the counties and airports around a point
    static List<Station> NearLinks(double lat, double lon)
    {
        List<Station> res = new List<Station>();
        List<PlaceDb.County> cs = PlaceDb.NearCounties(lat, lon, 3, 60);
        foreach (PlaceDb.County c in cs)
        {
            if (c.State == "TX")
                res.Add(new Station { Id = "web:https://www.broadcastify.com/listen/ctid/" + (2543 + (int.Parse(c.Fips) - 48041) / 2), Name = c.Name + " County scanners", Sub = "Broadcastify, opens in browser", Type = "safety" });
            else
            {
                res.Add(new Station { Id = "web:https://www.broadcastify.com/listen/stid/" + int.Parse(c.Fips.Substring(0, 2)), Name = CityDb.StateName(c.State) + " scanners (pick " + c.Name + ")", Sub = "Broadcastify, opens in browser", Type = "safety" });
                break;
            }
        }
        foreach (string[] a in PlaceDb.NearAirports(lat, lon, 3, 50))
            res.Add(new Station { Id = "web:https://www.liveatc.net/search/?icao=" + a[1], Name = a[3] + " (" + a[1] + ")", Sub = "Check LiveATC, opens in browser", Type = "air" });
        res.Add(new Station { Id = "web:https://openmhz.com/systems", Name = "OpenMHz recorded scanner calls", Sub = "Pick a system, opens in browser", Type = "safety" });
        foreach (Station s in res) Remember(s);
        return res;
    }

    // ---------- direct station directory (Radio Browser, community run, free) ----------

    static string RbGet(string path)
    {
        Exception last = null;
        for (int k = 0; k < rbServers.Length; k++)
        {
            int idx = (rbIdx + k) % rbServers.Length;
            try
            {
                WebResult r = Fetch("https://" + rbServers[idx] + "/json/" + path, 60L * 1024 * 1024);
                if (r.Text != null && r.Text.Length > 0) { rbIdx = idx; return r.Text; }
            }
            catch (Exception ex) { last = ex; Log("radio-browser " + rbServers[idx] + ": " + ex.Message); }
        }
        throw last ?? new Exception("no response");
    }

    static double Num(Dictionary<string, object> d, string key)
    {
        double v;
        return double.TryParse(Str(d, key), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
    }

    static List<RbItem> RbSearch(string query)
    {
        string txt = RbGet("stations/search?hidebroken=true&" + query);
        List<RbItem> res = new List<RbItem>();
        JavaScriptSerializer ser = new JavaScriptSerializer();
        ser.MaxJsonLength = int.MaxValue;
        IEnumerable en = ser.DeserializeObject(txt) as IEnumerable;
        if (en == null) return res;
        foreach (object o in en)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) continue;
            string uuid = Str(d, "stationuuid");
            string url = Str(d, "url_resolved");
            if (url.Length == 0) url = Str(d, "url");
            string codec = Str(d, "codec").ToUpperInvariant();
            if (uuid.Length == 0 || url.Length == 0) continue;
            if (Str(d, "hls") == "1" || codec.Contains("OGG") || codec.Contains("FLAC") || codec.Contains("OPUS")) continue; // not playable by the Windows player
            RbItem it = new RbItem();
            it.Uuid = uuid;
            it.Codec = codec;
            it.State = Str(d, "state");
            it.Tags = Str(d, "tags");
            double kb = Num(d, "bitrate");
            double lat = Num(d, "geo_lat"), lon = Num(d, "geo_long");
            it.Has = !double.IsNaN(lat) && !double.IsNaN(lon) && (Math.Abs(lat) > 0.0001 || Math.Abs(lon) > 0.0001);
            it.Lat = lat;
            it.Lon = lon;
            it.Cc = Str(d, "countrycode").ToUpperInvariant();
            double cl = Num(d, "clickcount");
            it.Clicks = double.IsNaN(cl) ? 0 : (int)cl;
            it.St = new Station { Id = "rb:" + uuid, Name = Str(d, "name").Trim(), Url = url, Kbps = double.IsNaN(kb) ? 0 : (int)kb, Logo = Str(d, "favicon") };
            if (it.St.Name.Length == 0) continue;
            it.St.Type = Kinds.Of(it.St.Name, it.Tags);
            string page = OfficialPage(url);
            if (page != null) { it.St.Id = "web:" + page; it.St.Url = ""; if (!Kinds.IsLive(it.St.Type)) it.St.Type = page.Contains("liveatc") ? "air" : "safety"; }
            CityDb.Locate(it, Str(d, "iso_3166_2").ToUpperInvariant());
            if (it.Cc == "US" && !Kinds.IsLive(it.St.Type))
            {
                Lic lic = FccDb.FromName(it.St.Name, it.Admin);
                if (lic != null) { it.Lat = lic.Lat; it.Lon = lic.Lon; it.Has = true; it.Approx = 0; it.Admin = lic.State; it.Call = lic.Base; it.State = lic.Label; }
            }
            Remember(it.St);
            res.Add(it);
        }
        return res;
    }

    static GeoHit Geocode(string q)
    {
        string qq = Regex.IsMatch(q.Trim(), @"^\d{5}$") ? q.Trim() + ", USA" : q;
        WebResult r = Fetch("https://nominatim.openstreetmap.org/search?format=json&addressdetails=1&limit=1&q=" + Uri.EscapeDataString(qq));
        if (r.Text == null) return null;
        JavaScriptSerializer ser = new JavaScriptSerializer();
        IEnumerable en = ser.DeserializeObject(r.Text) as IEnumerable;
        if (en == null) return null;
        foreach (object o in en)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) continue;
            GeoHit g = new GeoHit();
            if (!double.TryParse(Str(d, "lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out g.Lat)) continue;
            if (!double.TryParse(Str(d, "lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out g.Lon)) continue;
            g.Name = Str(d, "display_name");
            g.IsState = Str(d, "addresstype") == "state";
            Dictionary<string, object> a = d.ContainsKey("address") ? d["address"] as Dictionary<string, object> : null;
            if (a != null)
            {
                g.State = Str(a, "state");
                string cc = Str(a, "country_code");
                if (cc.Length > 0) g.Cc = cc;
                g.City = Str(a, "city");
                if (g.City.Length == 0) g.City = Str(a, "town");
                if (g.City.Length == 0) g.City = Str(a, "village");
                if (g.City.Length == 0) g.City = Str(a, "hamlet");
            }
            return g;
        }
        return null;
    }

    // ---------- radio map (opens in your browser, talks to this app over loopback) ----------

    void OpenMap()
    {
        try
        {
            if (ctrl == null) ctrl = new ControlServer(Control);
            Process.Start(new ProcessStartInfo("http://127.0.0.1:" + ctrl.Port + "/map?t=" + ctrl.Token) { UseShellExecute = true });
            SetStatus("Map opened in your browser");
        }
        catch (Exception ex) { SetStatus("Couldn't open the map: " + ex.Message); Log("map failed: " + ex.Message); }
    }

    static HttpReply JsonReply(object o)
    {
        JavaScriptSerializer ser = new JavaScriptSerializer();
        ser.MaxJsonLength = int.MaxValue;
        HttpReply r = new HttpReply();
        r.Body = Encoding.UTF8.GetBytes(ser.Serialize(o));
        return r;
    }

    static object[] Row(RbItem it)
    {
        return new object[] { it.St.Id, it.St.Name, it.Has ? (object)Math.Round(it.Lat, 4) : null, it.Has ? (object)Math.Round(it.Lon, 4) : null, it.St.Kbps, it.Codec, it.Clicks, it.State, it.Approx, it.St.Type };
    }

    static HttpReply ErrReply(string msg)
    {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["error"] = msg;
        return JsonReply(d);
    }

    HttpReply Control(string path, Dictionary<string, string> q)
    {
        try
        {
            if (path == "/map")
            {
                string f = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "map.html");
                HttpReply r = new HttpReply();
                r.Type = "text/html; charset=utf-8";
                if (!File.Exists(f)) { r.Status = 404; r.Body = Encoding.UTF8.GetBytes("map.html is missing - keep it in the same folder as the app"); return r; }
                r.Body = Encoding.UTF8.GetBytes(File.ReadAllText(f, Encoding.UTF8));
                return r;
            }
            if (path == "/api/geocode")
            {
                string gq;
                if (!q.TryGetValue("q", out gq) || gq.Trim().Length == 0) return ErrReply("empty search");
                GeoHit g = Geocode(gq);
                if (g == null) return ErrReply("place not found");
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["lat"] = g.Lat; d["lon"] = g.Lon; d["state"] = g.State; d["cc"] = g.Cc.ToUpperInvariant(); d["name"] = g.Name; d["isState"] = g.IsState;
                return JsonReply(d);
            }
            if (path == "/api/stations")
            {
                string cc;
                if (!q.TryGetValue("cc", out cc) || !Regex.IsMatch(cc, "^[A-Za-z]{2}$")) cc = "US";
                cc = cc.ToUpperInvariant();
                List<RbItem> items = LoadCountry(cc);
                List<object[]> rows = new List<object[]>();
                foreach (RbItem it in items)
                    rows.Add(Row(it));
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["stations"] = rows;
                return JsonReply(d);
            }
            if (path == "/api/live")
            {
                string src;
                if (!q.TryGetValue("src", out src) || Array.IndexOf(liveSources, src) < 0) return ErrReply("unknown source");
                List<object[]> rows = new List<object[]>();
                foreach (RbItem it in LoadLive(src)) rows.Add(Row(it));
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["stations"] = rows;
                return JsonReply(d);
            }
            if (path == "/api/search")
            {
                string sq, msg;
                if (!q.TryGetValue("q", out sq) || sq.Trim().Length < 2) return ErrReply("empty search");
                List<object[]> rows = new List<object[]>();
                foreach (Station x in FindByName(sq.Trim(), out msg)) rows.Add(new object[] { x.Id, x.Name, null, null, 0, "", 0, x.Sub, 0, x.Type });
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["stations"] = rows;
                return JsonReply(d);
            }
            if (path == "/api/local")
            {
                string la, lo;
                double lat = 0, lon = 0;
                if (!q.TryGetValue("lat", out la) || !q.TryGetValue("lon", out lo) ||
                    !double.TryParse(la, NumberStyles.Float, CultureInfo.InvariantCulture, out lat) || !double.TryParse(lo, NumberStyles.Float, CultureInfo.InvariantCulture, out lon)) return ErrReply("bad position");
                List<string> replaced = new List<string>();
                List<object[]> rows = new List<object[]>();
                foreach (RbItem it in LocalAround(lat, lon, replaced)) rows.Add(Row(it));
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["stations"] = rows;
                d["replaced"] = replaced;
                return JsonReply(d);
            }
            if (path == "/api/near")
            {
                string la, lo;
                double lat = 0, lon = 0;
                if (!q.TryGetValue("lat", out la) || !q.TryGetValue("lon", out lo) ||
                    !double.TryParse(la, NumberStyles.Float, CultureInfo.InvariantCulture, out lat) || !double.TryParse(lo, NumberStyles.Float, CultureInfo.InvariantCulture, out lon)) return ErrReply("bad position");
                List<object[]> rows = new List<object[]>();
                foreach (Station s in NearLinks(lat, lon)) rows.Add(new object[] { s.Id, s.Name, null, null, 0, s.Sub, 0, "", 0, s.Type });
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["stations"] = rows;
                return JsonReply(d);
            }
            if (path == "/api/play")
            {
                string u;
                Station st = null;
                if (q.TryGetValue("u", out u)) lock (known) known.TryGetValue(u, out st);   // only things we listed ourselves
                if (st == null || st.Id.StartsWith("web:")) return ErrReply("unknown station, reload the map");
                win.Dispatcher.BeginInvoke(new Action(delegate { Play(st); }));
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["ok"] = true;
                return JsonReply(d);
            }
            if (path == "/api/status")
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                string[] now = (string[])win.Dispatcher.Invoke(new Func<string[]>(delegate
                {
                    string state = playing ? (paused ? "paused" : (opened ? "playing" : "connecting")) : (failMsg.Length > 0 ? "failed" : "stopped");
                    return new string[] { state, current != null ? current.Name : "", failMsg };
                }));
                d["state"] = now[0];
                d["name"] = now[1];
                d["why"] = now[2];
                return JsonReply(d);
            }
            HttpReply nf = new HttpReply();
            nf.Status = 404;
            nf.Type = "text/plain";
            nf.Body = Encoding.UTF8.GetBytes("not found");
            return nf;
        }
        catch (Exception ex)
        {
            Log("map request failed: " + ex.Message);
            return ErrReply(ex.Message);
        }
    }

    static List<Station> SearchStations(string q, bool stationsOnly)
    {
        string url = "https://opml.radiotime.com/Search.ashx?render=json&formats=" + AllFormats + (stationsOnly ? "&filter=s" : "") + "&query=" + Uri.EscapeDataString(q);
        WebResult r = Fetch(url);
        List<Station> acc = new List<Station>();
        if (r.Text == null) return acc;
        JavaScriptSerializer ser = new JavaScriptSerializer();
        ser.MaxJsonLength = int.MaxValue;
        object root = ser.DeserializeObject(r.Text);
        Dictionary<string, object> d = root as Dictionary<string, object>;
        if (d != null && d.ContainsKey("body")) Flatten(d["body"], acc);
        return acc;
    }

    static string Str(Dictionary<string, object> d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";
    }

    // stations offered only in formats this player can't handle open on tunein.com instead
    static string PlayId(string gid, string formats)
    {
        string f = "," + formats.ToLowerInvariant().Replace(" ", "") + ",";
        return formats.Length == 0 || f.Contains(",mp3,") || f.Contains(",aac,") ? gid : "web:https://tunein.com/station/?stationId=" + gid.Substring(1);
    }

    static void Flatten(object node, List<Station> acc)
    {
        Dictionary<string, object> d = node as Dictionary<string, object>;
        if (d != null)
        {
            string gid = Str(d, "guide_id");
            if (gid.StartsWith("s") && Str(d, "item") == "station" && Str(d, "key") != "unavailable")
            {
                bool dup = false;
                foreach (Station x in acc) if (x.Id == gid || x.Id.EndsWith("stationId=" + gid.Substring(1))) dup = true;
                if (!dup)
                {
                    string sub = Str(d, "subtext");
                    if (sub.Length > 40) sub = sub.Substring(0, 40) + "\u2026";
                    acc.Add(new Station { Id = PlayId(gid, Str(d, "formats")), Name = Str(d, "text"), Sub = sub });
                }
            }
            if (d.ContainsKey("children")) Flatten(d["children"], acc);
            return;
        }
        IEnumerable en = node as IEnumerable;
        if (en != null && !(node is string)) foreach (object o in en) Flatten(o, acc);
    }

    // ---------- settings ----------

    static string Clean(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }

    static string Pack(Station s) { return Clean(s.Id) + "\t" + Clean(s.Name) + "\t" + Clean(s.Sub) + "\t" + Clean(s.Url) + "\t" + s.Kbps + "\t" + Clean(s.Logo) + "\t" + Clean(s.Type); }

    static Station Unpack(string v)
    {
        string[] p = v.Split('\t');
        if (p.Length == 0 || p[0].Length == 0) return null;
        int kb = 0;
        if (p.Length > 4) int.TryParse(p[4], out kb);
        string ty = p.Length > 6 && p[6].Length > 0 ? p[6] : Kinds.Of(p.Length > 1 ? p[1] : "", p.Length > 2 ? p[2] : "");
        return new Station { Type = ty, Id = p[0], Name = p.Length > 1 ? p[1] : p[0], Sub = p.Length > 2 ? p[2] : "", Url = p.Length > 3 ? p[3] : "", Kbps = kb, Logo = p.Length > 5 ? p[5] : "" };
    }

    // first run after the rename: bring favorites and settings over from the old "TuneInMini" folder
    static void ImportOldSettings()
    {
        try
        {
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TuneInMini", "settings.txt");
            if (File.Exists(CfgFile) || !File.Exists(old)) return;
            Directory.CreateDirectory(DataDir);
            File.Copy(old, CfgFile);
        }
        catch (Exception ex) { Log("couldn't import old settings: " + ex.Message); }
    }

    void LoadConfig()
    {
        ImportOldSettings();
        try
        {
            if (File.Exists(CfgFile))
            {
                foreach (string line in File.ReadAllLines(CfgFile, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i < 0) continue;
                    string k = line.Substring(0, i), v = line.Substring(i + 1);
                    if (k == "vol") { double d; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) volume = Math.Max(0, Math.Min(1, d)); }
                    else if (k == "top") topmost = v != "0";
                    else if (k == "seed") seeded = v == "1";
                    else if (k == "pos")
                    {
                        string[] p = v.Split(';');
                        double l, t;
                        if (p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out l) && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out t)) { posLeft = l; posTop = t; }
                    }
                    else if (k == "dock") dockMode = v == "1";
                    else if (k == "dockside") dockSide = v == "L" ? "L" : "R";
                    else if (k == "dockx") { double d; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) dockEdge = d; }
                    else if (k == "docky") { double d; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) dockTopPos = d; }
                    else if (k == "fav") { Station s = Unpack(v); if (s != null) favs.Add(s); }
                    else if (k == "last") current = Unpack(v);
                }
            }
            if (!seeded)
            {
                bool has = false;
                foreach (Station f in favs) if (f.Id == "s26809") has = true;
                if (!has) favs.Add(new Station { Id = "s26809", Name = "The Zone", Sub = "KZNE 1150 AM, College Station TX" });
                seeded = true;
            }
        }
        catch { }
    }

    void SaveConfig()
    {
        Directory.CreateDirectory(DataDir);
        List<string> lines = new List<string>();
        lines.Add("seed=1");
        lines.Add("vol=" + volume.ToString("0.###", CultureInfo.InvariantCulture));
        lines.Add("top=" + (topmost ? "1" : "0"));
        if (win != null && win.IsVisible) lines.Add("pos=" + win.Left.ToString("0", CultureInfo.InvariantCulture) + ";" + win.Top.ToString("0", CultureInfo.InvariantCulture));
        else if (posLeft.HasValue && posTop.HasValue) lines.Add("pos=" + posLeft.Value.ToString("0", CultureInfo.InvariantCulture) + ";" + posTop.Value.ToString("0", CultureInfo.InvariantCulture));
        lines.Add("dock=" + (dockMode ? "1" : "0"));
        lines.Add("dockside=" + dockSide);
        if (!double.IsNaN(dockEdge)) lines.Add("dockx=" + dockEdge.ToString("0.##", CultureInfo.InvariantCulture));
        if (!double.IsNaN(dockTopPos)) lines.Add("docky=" + dockTopPos.ToString("0.##", CultureInfo.InvariantCulture));
        if (current != null) lines.Add("last=" + Pack(current));
        foreach (Station f in favs) lines.Add("fav=" + Pack(f));
        File.WriteAllLines(CfgFile, lines.ToArray(), Encoding.UTF8);
    }
}
