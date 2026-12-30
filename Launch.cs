using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

// Getting the app open quickly: one running copy, shortcuts, and starting with Windows.

partial class RadioApp
{
    const string ShowSignal = @"Local\ComeAndStreamIt.Show";
    const string OneCopy = @"Local\ComeAndStreamIt.One";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static Mutex oneCopy;
    static EventWaitHandle showSignal;
    bool startMenuDone;

    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    // false = the app is already running; it has been told to show itself
    static bool FirstCopy(bool quiet)
    {
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignal);
        bool first;
        oneCopy = new Mutex(true, OneCopy, out first);
        if (first) return true;
        if (!quiet)
        {
            AllowSetForegroundWindow(-1);
            showSignal.Set();
        }
        return false;
    }

    void WatchForSecondLaunch()
    {
        Thread t = new Thread(delegate()
        {
            while (showSignal.WaitOne())
                win.Dispatcher.BeginInvoke(new Action(ShowFromOutside));
        });
        t.IsBackground = true;
        t.Start();
    }

    void ShowFromOutside()
    {
        if (mapWin != null && mapFull) { mapWin.WindowState = WindowState.Maximized; mapWin.Activate(); return; }
        if (dockMode) { SetDockMode(false); return; }
        win.Show();
        win.WindowState = WindowState.Normal;
        win.Activate();
        if (!topmost) { win.Topmost = true; win.Topmost = false; }
    }

    static string ExePath { get { return typeof(RadioApp).Assembly.Location; } }

    static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppInfo.Name + ".lnk"); } }
    static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppInfo.Name + ".lnk"); } }

    static void MakeShortcut(string path)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        dynamic shell = Activator.CreateInstance(t);
        dynamic lnk = shell.CreateShortcut(path);
        lnk.TargetPath = ExePath;
        lnk.WorkingDirectory = Path.GetDirectoryName(ExePath);
        lnk.IconLocation = ExePath + ",0";
        lnk.Description = "Internet radio with no ads";
        lnk.Save();
    }

    static bool StartsWithWindows()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue(AppInfo.Id) != null;
    }

    static void SetStartsWithWindows(bool on)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(AppInfo.Id, "\"" + ExePath + "\" --tray");
            else k.DeleteValue(AppInfo.Id, false);
        }
    }

    // first run: put it in the Start menu; later runs: keep shortcuts pointing here if the folder moved
    void SetUpShortcuts()
    {
        try
        {
            if (!startMenuDone || File.Exists(StartMenuLink)) MakeShortcut(StartMenuLink);
            if (File.Exists(DesktopLink)) MakeShortcut(DesktopLink);
            if (StartsWithWindows()) SetStartsWithWindows(true);
            if (!startMenuDone) { startMenuDone = true; SaveConfig(); }
        }
        catch (Exception ex) { Log("shortcuts: " + ex.Message); }
    }

    void Attempt(string done, Action a)
    {
        try { a(); SetStatus(done); }
        catch (Exception ex) { SetStatus("Couldn't do that: " + ex.Message); Log("settings: " + ex.Message); }
    }

    void ShowSettingsMenu(UIElement under)
    {
        ContextMenu m = new ContextMenu { Background = Brushes.White, Foreground = Brushes.Black };

        bool startup = false;
        try { startup = StartsWithWindows(); } catch { }
        MenuItem run = new MenuItem { Header = "Start with Windows (in the tray)", IsChecked = startup };
        run.Click += delegate { Attempt(startup ? "Won't start with Windows" : "Will start with Windows", delegate { SetStartsWithWindows(!startup); }); };
        m.Items.Add(run);

        bool desk = File.Exists(DesktopLink);
        MenuItem d = new MenuItem { Header = "Desktop icon", IsChecked = desk };
        d.Click += delegate { Attempt(desk ? "Desktop icon removed" : "Desktop icon added", delegate { if (desk) File.Delete(DesktopLink); else MakeShortcut(DesktopLink); }); };
        m.Items.Add(d);

        bool start = File.Exists(StartMenuLink);
        MenuItem s = new MenuItem { Header = "In the Start menu", IsChecked = start };
        s.Click += delegate { Attempt(start ? "Removed from Start menu" : "Added to Start menu", delegate { if (start) File.Delete(StartMenuLink); else MakeShortcut(StartMenuLink); }); };
        m.Items.Add(s);

        MenuItem pin = new MenuItem { Header = "Pin to taskbar\u2026" };
        pin.Click += delegate
        {
            MessageBox.Show(win, "Windows only lets you do this yourself:\n\nRight-click the " + AppInfo.Name + " icon on the taskbar (while this window is open) and choose \"Pin to taskbar\".", AppInfo.Name);
        };
        m.Items.Add(pin);

        m.PlacementTarget = under;
        m.IsOpen = true;
    }
}
