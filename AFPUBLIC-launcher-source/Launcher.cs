// AFPUBLIC launcher: updates AFPUBLIC from the latest GitHub release, then starts Astroflux.
// It asks once whether the player uses the Steam or the itch.io version and remembers the answer.
// Kept to C# 5 so the compiler that comes with Windows can build it (see build.cmd).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    // ---- The only line to change if the repository moves. ----
    const string Repo = "coconutbomb/afpublic";

#if TEST
    static readonly string Site = Environment.GetEnvironmentVariable("AF_TEST_SITE");
#else
    const string Site = "https://github.com";
#endif
    // The chosen version. Only changed while no work is running.
    static bool steam;
    static string Edition { get { return steam ? "steam" : "itch"; } }
    static string Store { get { return StoreName(steam); } }
    static string StoreName(bool s) { return s ? "Steam" : "itch.io"; }
    const string SteamAppId = "489560";

    static readonly Color Bg = Color.FromArgb(0x0a, 0x18, 0x20), Edge = Color.FromArgb(0x3a, 0x74, 0x80),
        Track = Color.FromArgb(0x16, 0x30, 0x3c), Gold = Color.FromArgb(0xff, 0xd8, 0x4a), Sub = Color.FromArgb(0x9f, 0xb8, 0xc4);

    static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AFPUBLIC");
    static readonly string ChoiceFile = Path.Combine(Home, "launcher.txt");
    static string Tmp { get { return Path.Combine(Home, "tmp-" + Edition); } }
    static string StateFile { get { return Path.Combine(Home, "launcher-" + Edition + ".txt"); } }

    static Form form;
    static Label status, versions, percent, swap;
    static Button pickSteam, pickItch;
    static Bar bar;
    static float scale = 1f;
    static volatile bool closing, switching;
    static bool cancelled { get { return closing || switching; } }
    static volatile HttpWebRequest current;

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    class Problem : Exception { public Problem(string m) : base(m) { } }

    // ---- What was used last time: game folder, version, and the download's fingerprint ----
    static string savedDir, savedVersion, savedTag;

    static void ReadState()
    {
        savedDir = savedVersion = savedTag = null;
        try
        {
            string[] l = File.ReadAllLines(StateFile);
            if (l.Length > 0) savedDir = l[0].Trim();
            if (l.Length > 1) savedVersion = l[1].Trim();
            if (l.Length > 2) savedTag = l[2].Trim();
        }
        catch { }
    }

    // "steam", "itch", or null if the player hasn't chosen yet.
    static string ReadChoice()
    {
        try { string c = File.ReadAllText(ChoiceFile).Trim(); return c == "steam" || c == "itch" ? c : null; }
        catch { return null; }
    }

    static void WriteChoice()
    {
        try { Directory.CreateDirectory(Home); File.WriteAllText(ChoiceFile, Edition); } catch { }
    }

    static void WriteState()
    {
        try
        {
            Directory.CreateDirectory(Home);
            File.WriteAllText(StateFile, (savedDir ?? "") + "\r\n" + (savedVersion ?? "") + "\r\n" + (savedTag ?? "") + "\r\n");
        }
        catch { }
    }

    // ---- GitHub ----
    static HttpWebRequest Req(string url, string method, bool follow, int timeout)
    {
        var r = (HttpWebRequest)WebRequest.Create(url);
        r.Method = method;
        r.UserAgent = "AFPUBLIC-launcher";
        r.Timeout = timeout;
        r.ReadWriteTimeout = 30000;
        r.AllowAutoRedirect = follow;
        current = r;
        return r;
    }

    // github.com/<repo>/releases/latest forwards to .../releases/tag/<tag>; the tag is all we need. (No API, so no hourly limit.)
    static string LatestTag()
    {
        string url = Site + "/" + Repo + "/releases/latest";
        for (int i = 0; i < 5; i++)
        {
            using (var resp = (HttpWebResponse)Req(url, "HEAD", false, 10000).GetResponse())
            {
                string to = resp.Headers["Location"];
                if (string.IsNullOrEmpty(to)) break;
                url = new Uri(new Uri(url), to).AbsoluteUri;
                int at = url.IndexOf("/releases/tag/", StringComparison.Ordinal);
                if (at >= 0) return Uri.UnescapeDataString(url.Substring(at + 14));
            }
        }
        throw new Problem("No AFPUBLIC release was found.");
    }

    static string VersionOf(string tag) { return Regex.Replace(tag, "^[vV]", ""); }

    static string ZipUrl(string tag)
    {
        return Site + "/" + Repo + "/releases/download/" + Uri.EscapeDataString(tag) + "/AFPUBLICv" + VersionOf(tag) + "-" + Edition + ".zip";
    }

    // Changes if the zip of a release is replaced. Not essential, so any failure is ignored.
    static string Fingerprint(string tag)
    {
        try { using (var r = Req(ZipUrl(tag), "HEAD", true, 8000).GetResponse()) return r.Headers["ETag"]; }
        catch { return null; }
    }

    static void Download(string url, string file)
    {
        using (var resp = Req(url, "GET", true, 20000).GetResponse())
        {
            long total = resp.ContentLength, done = 0;
            using (var input = resp.GetResponseStream())
            using (var output = File.Create(file))
            {
                var buf = new byte[1 << 16];
                int n;
                while ((n = input.Read(buf, 0, buf.Length)) > 0)
                {
                    if (cancelled) return;
                    output.Write(buf, 0, n);
                    done += n;
                    if (total > 0) Show(null, (int)(done * 100 / total));
                }
            }
            if (total > 0 && done != total) throw new Problem("The download was cut off.");
        }
    }

    // ---- The game folder ----
    static string Asar(string dir) { return Path.Combine(Path.Combine(dir, "resources"), "app.asar"); }

    static string ReadAsar(string file)
    {
        try
        {
            using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(s, Encoding.GetEncoding(28591))) return r.ReadToEnd();
        }
        catch { return null; }
    }

    static bool IsAstroflux(string asar) { return asar != null && asar.Contains("\"astroflux-steam\""); }

    // The AFPUBLIC version inside an app.asar, or null for the plain game.
    static string ModVersion(string asar)
    {
        if (asar == null) return null;
        var m = Regex.Match(asar, "\"AFPUBLIC (\\d+(?:\\.\\d+)+)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    static bool IsGame(string dir)
    {
        try
        {
            if (string.IsNullOrEmpty(dir)) return false;
            // If the computer went off in the middle of a swap, put the game's file back.
            if (!File.Exists(Asar(dir)) && File.Exists(Asar(dir) + ".old")) File.Move(Asar(dir) + ".old", Asar(dir));
            return File.Exists(Asar(dir)) && RightStore(dir) && IsAstroflux(ReadAsar(Asar(dir)));
        }
        catch { return false; }
    }

    // The Steam and itch.io versions sign in differently, so never mix them up.
    static bool RightStore(string dir)
    {
        bool steamGame = dir.Replace('\\', '/').IndexOf("/steamapps/", StringComparison.OrdinalIgnoreCase) >= 0;
        if (steam) return steamGame || !File.Exists(Path.Combine(Path.Combine(dir, "resources"), "edition.json"));
        return !steamGame;
    }

    static bool HasLibraries(string dir)
    {
        return Directory.Exists(Path.Combine(Path.Combine(Asar(dir) + ".unpacked", "node_modules"), "steamworks-ffi-node"));
    }

    // Astroflux with its app.asar deleted or damaged. The download replaces that file, so this can be repaired.
    // sure: Steam itself says this is the folder. Otherwise something else in it has to show that it's Astroflux.
    static bool IsBroken(string dir, bool sure)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || !RightStore(dir) || IsGame(dir)) return false;
            string exe = GameExe(dir);
            if (exe == null) return false;   // uninstalled
            return sure || Path.GetFileName(exe).StartsWith("astroflux", StringComparison.OrdinalIgnoreCase)
                || HasLibraries(dir) || IsAstroflux(ReadAsar(Asar(dir) + ".original"));
        }
        catch { return false; }
    }

    static string Reg(RegistryKey root, string key, string name)
    {
        try { using (var k = root.OpenSubKey(key)) return k == null ? null : k.GetValue(name) as string; } catch { return null; }
    }

    static string SearchSteam(bool broken)
    {
        var roots = new List<string>();
        foreach (string s in new[] {
            Reg(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            Reg(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath") })
        {
            if (string.IsNullOrEmpty(s)) continue;
            roots.Add(s);
            try
            {
                string vdf = File.ReadAllText(Path.Combine(Path.Combine(s, "steamapps"), "libraryfolders.vdf"));
                foreach (Match m in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\"")) roots.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { }
        }
        foreach (string r in roots)
        {
            try
            {
                string apps = Path.Combine(r, "steamapps");
                string acf = File.ReadAllText(Path.Combine(apps, "appmanifest_" + SteamAppId + ".acf"));
                var m = Regex.Match(acf, "\"installdir\"\\s+\"([^\"]+)\"");
                string dir = Path.Combine(Path.Combine(apps, "common"), m.Groups[1].Value);
                if (m.Success && (broken ? IsBroken(dir, true) : IsGame(dir))) return dir;
            }
            catch { }
        }
        return null;
    }

    static string SearchItch(bool broken)
    {
        string apps = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "itch"), "apps");
        return Look(apps, 4, broken);
    }

    static string Look(string dir, int deep, bool broken)
    {
        if (broken ? IsBroken(dir, false) : IsGame(dir)) return dir;
        if (deep == 0) return null;
        try
        {
            foreach (string d in Directory.GetDirectories(dir)) { string f = Look(d, deep - 1, broken); if (f != null) return f; }
        }
        catch { }
        return null;
    }

    static string FindGame()
    {
        string here = Path.GetDirectoryName(Application.ExecutablePath);
        if (IsGame(here)) return here;
        if (IsGame(savedDir) || IsBroken(savedDir, false)) return savedDir;
        string found = steam ? SearchSteam(false) : SearchItch(false);
        if (found != null) return found;
        if (IsBroken(here, false)) return here;
        found = steam ? SearchSteam(true) : SearchItch(true);
        if (found != null) return found;
        return (string)form.Invoke((Func<string>)delegate
        {
            while (true)
            {
                if (MessageBox.Show(form, "AFPUBLIC couldn't find the " + Store + " version of Astroflux on this computer.\n\n" +
                    "Click OK, then choose the game's .exe file. You only have to do this once.",
                    "AFPUBLIC", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return null;
                using (var d = new OpenFileDialog { Title = "Choose the Astroflux game", Filter = "Astroflux (*.exe)|*.exe" })
                {
                    if (d.ShowDialog(form) != DialogResult.OK) return null;
                    string dir = Path.GetDirectoryName(d.FileName);
                    if (IsGame(dir) || IsBroken(dir, false)) return dir;
                }
                MessageBox.Show(form, "That isn't the " + Store + " version of Astroflux.", "AFPUBLIC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });
    }

    // The game's own .exe: named after the game if possible, otherwise the biggest one in the folder.
    static string GameExe(string dir)
    {
        string best = null; long size = -1; bool named = false;
        foreach (string f in Directory.GetFiles(dir, "*.exe"))
        {
            string n = Path.GetFileName(f);
            if (n.StartsWith("AFPUBLIC", StringComparison.OrdinalIgnoreCase)) continue;
            bool nm = n.StartsWith("astroflux", StringComparison.OrdinalIgnoreCase);
            long l = new FileInfo(f).Length;
            if (best == null || (nm && !named) || (nm == named && l > size)) { best = f; size = l; named = nm; }
        }
        return best;
    }

    static bool GameOpen(string dir)
    {
        try
        {
            string exe = GameExe(dir);
            if (exe != null && Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Length > 0) return true;
        }
        catch { }
        if (!File.Exists(Asar(dir))) return false;
        try { using (new FileStream(Asar(dir), FileMode.Open, FileAccess.Read, FileShare.None)) return false; }
        catch (IOException) { return true; }
        catch { return false; }
    }

    // ---- Updating ----
    static void Install(string dir, string tag)
    {
        string want = VersionOf(tag), zip = Path.Combine(Tmp, "afpublic.zip"), fresh = Path.Combine(Tmp, "app.asar");
        if (Directory.Exists(Tmp)) Directory.Delete(Tmp, true);
        Directory.CreateDirectory(Tmp);
        try
        {
            Download(ZipUrl(tag), zip);
            if (cancelled) return;
            using (var z = ZipFile.OpenRead(zip))
            {
                var e = z.GetEntry("app.asar");
                if (e == null) throw new Problem("The download has no app.asar in it.");
                e.ExtractToFile(fresh, true);
                if (new FileInfo(fresh).Length != e.Length) throw new Problem("The download is damaged.");
            }
            string text = ReadAsar(fresh);
            if (!IsAstroflux(text) || ModVersion(text) != want) throw new Problem("The download isn't AFPUBLIC " + want + ".");

            while (GameOpen(dir))
            {
                if (cancelled) return;
                Show("Close Astroflux to finish the update", 100);
                Thread.Sleep(500);
            }
            Show("Installing...", 100);

            // Put the new file next to the old one first, so the swap itself is instant and can be undone.
            string live = Asar(dir), next = live + ".new", old = live + ".old";
            Directory.CreateDirectory(Path.GetDirectoryName(live));
            File.Copy(fresh, next, true);
            if (File.Exists(old)) File.Delete(old);
            string now = ReadAsar(live);
            if (IsAstroflux(now) && !now.Contains("AFPUBLIC")) File.Copy(live, live + ".original", true);   // the plain game, to go back to
            bool had = File.Exists(live);
            if (had) File.Move(live, old);
            try { File.Move(next, live); }
            catch { if (had) File.Move(old, live); throw; }
            try { File.Delete(old); } catch { }
        }
        finally { try { Directory.Delete(Tmp, true); } catch { } }
    }

    static string Explain(Exception ex)
    {
        if (ex is Problem) return ex.Message;
        if (ex is UnauthorizedAccessException)
            return "Windows didn't allow changes in the game folder. Right-click this launcher and choose \"Run as administrator\" once.";
        var web = ex as WebException;
        if (web != null)
        {
            var r = web.Response as HttpWebResponse;
            if (r != null && r.StatusCode == HttpStatusCode.NotFound) return "The newest release has no " + Store + " download yet.";
            return "The update server couldn't be reached.";
        }
        return ex.Message;
    }

    static void Start(string dir)
    {
        string exe = GameExe(dir);
        // Through Steam, so the login, the overlay and any launch options work as usual.
        if (steam) try { Process.Start("steam://rungameid/" + SteamAppId); return; } catch { }
        if (exe == null) throw new Problem("The game's .exe file is missing.");
        // Started directly, not as a double-click would, so Windows doesn't ask about a downloaded game every time.
        try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = false }); }
        catch (System.ComponentModel.Win32Exception) { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir }); }
    }

    static string Repair()
    {
        return steam ? "repair the game in Steam: right-click Astroflux, Properties, Installed Files, Verify integrity of game files."
            : "reinstall the game from itch.io.";
    }

    static void Work()
    {
        bool ask = false;
        try
        {
            ReadState();
            Show("Looking for updates...", 0);
            string dir = FindGame();
            if (cancelled) return;
            if (dir == null) { ask = true; return; }
            savedDir = dir;
            WriteChoice();   // only once the game is found, so a wrong click isn't remembered

            string have = ModVersion(ReadAsar(Asar(dir))), problem = null;
            bool broken = !IsGame(dir);
            // app.asar can be replaced, the libraries next to it can't. Touch nothing until the store has repaired them.
            if (broken && !HasLibraries(dir))
                throw new Problem("More of Astroflux's files are missing, so it can't start.\n\nPlease " + Repair() + " Then open AFPUBLIC again.");
            Versions(have, null);
            try
            {
                string tag;
                try { tag = LatestTag(); }
                catch (WebException ex)
                {
                    var r = ex.Response as HttpWebResponse;
                    if (r != null && r.StatusCode == HttpStatusCode.NotFound) throw new Problem("No AFPUBLIC release was found.");
                    throw;
                }
                string want = VersionOf(tag), print = Fingerprint(tag);
                Versions(have, want);
                bool replaced = have == want && savedVersion == want && !string.IsNullOrEmpty(savedTag) && print != null && print != savedTag;
                if (have != want || replaced)
                {
                    Show(broken ? "Repairing Astroflux..." : have == null ? "Downloading AFPUBLIC..." : "Updating...", 0);
                    Install(dir, tag);
                    if (cancelled) return;
                    have = ModVersion(ReadAsar(Asar(dir)));
                    Versions(have, want);
                    savedVersion = want; savedTag = print;
                }
                else if (savedVersion != want) { savedVersion = want; savedTag = print; }
            }
            catch (Exception ex) { problem = Explain(ex); }
            WriteState();
            if (cancelled) return;

            if (broken && !IsGame(dir))
            {
                // No download and no app.asar: put the plain game back if there is a copy, otherwise it can't start.
                string plain = Asar(dir) + ".original";
                try { if (IsAstroflux(ReadAsar(plain))) File.Copy(plain, Asar(dir), true); } catch { }
                if (!IsGame(dir))
                    throw new Problem("Astroflux can't start, because its app.asar file is missing or damaged and AFPUBLIC couldn't replace it.\n\n" +
                        problem + "\n\nTry again later, or " + Repair());
            }
            if (problem != null)
            {
                string msg = have != null
                    ? "AFPUBLIC couldn't update.\n\n" + problem + "\n\nStart the game with version " + have + "?"
                    : "AFPUBLIC couldn't be installed.\n\n" + problem + "\n\nStart the game without it?";
                if (!(bool)form.Invoke((Func<bool>)delegate
                    { return MessageBox.Show(form, msg, "AFPUBLIC", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes; })) return;
            }
            // A moment to read the version, or to switch, before the game starts.
            Show("Starting Astroflux (" + Store + ")...", 100);
            for (int i = 0; i < 15 && !cancelled; i++) Thread.Sleep(100);
            form.Invoke((MethodInvoker)delegate { swap.Visible = false; });
            if (cancelled) return;
            Start(dir);
            Thread.Sleep(300);
        }
        catch (Exception ex)
        {
            if (!cancelled) form.Invoke((MethodInvoker)delegate { MessageBox.Show(form, Explain(ex), "AFPUBLIC", MessageBoxButtons.OK, MessageBoxIcon.Error); });
        }
        finally
        {
            try
            {
                form.BeginInvoke((MethodInvoker)delegate
                {
                    if (switching) { switching = false; Go(!steam); }
                    else if (ask) Ask();
                    else form.Close();
                });
            }
            catch { }
        }
    }

    // ---- Steam or itch.io ----
    static void Mode(bool asking)
    {
        pickSteam.Visible = pickItch.Visible = asking;
        status.Visible = percent.Visible = bar.Visible = swap.Visible = !asking;
    }

    static void Ask()
    {
        Mode(true);
        versions.Text = "Which version of Astroflux do you play?";
        pickSteam.Focus();
    }

    static void Go(bool useSteam)
    {
        steam = useSteam;
        Mode(false);
        versions.Text = "";
        swap.Text = "Switch to " + StoreName(!steam);
        new Thread(Work).Start();
    }

    // Stops the current run; when it has ended, Work starts again with the other version.
    static void Switch()
    {
        if (cancelled || !swap.Visible) return;
        swap.Visible = false;
        status.Text = "Switching to " + StoreName(!steam) + "...";
        switching = true;
        Abort();
    }

    static void Abort() { var c = current; if (c != null) try { c.Abort(); } catch { } }

    static Button Pick(string text, int x, bool useSteam)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, BackColor = Track, ForeColor = Color.White, Visible = false, Cursor = Cursors.Hand,
            Font = new Font("Segoe UI", 15 * scale, FontStyle.Bold, GraphicsUnit.Pixel), Location = new Point(P(x), P(88)), Size = new Size(P(182), P(40))
        };
        b.FlatAppearance.BorderColor = Edge;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(0x23, 0x49, 0x5a);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(0x2b, 0x5a, 0x6e);
        b.Click += delegate { Go(useSteam); };
        form.Controls.Add(b);
        return b;
    }

    // ---- The window ----
    static void Ui(MethodInvoker f) { if (!cancelled) try { form.BeginInvoke(f); } catch { } }

    static void Show(string text, int pct)
    {
        Ui(delegate
        {
            if (text != null) status.Text = text;
            bar.Value = Math.Min(100, pct);
            percent.Text = pct > 0 && pct < 100 ? pct + "%" : "";
        });
    }

    static void Versions(string have, string latest)
    {
        Ui(delegate
        {
            versions.Text = latest == null ? "Installed: " + (have ?? "none")
                : have == latest ? "Version " + have + ", up to date"
                : "Installed: " + (have ?? "none") + "     New: " + latest;
        });
    }

    static int P(int v) { return (int)Math.Round(v * scale); }

    static Label Text(string s, float px, bool bold, Color c, int x, int y, int w, int h, ContentAlignment a)
    {
        var l = new Label
        {
            Text = s, ForeColor = c, BackColor = Color.Transparent, AutoSize = false, TextAlign = a, UseMnemonic = false,
            Font = new Font("Segoe UI", px * scale, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel),
            Location = new Point(P(x), P(y)), Size = new Size(P(w), P(h))
        };
        form.Controls.Add(l);
        return l;
    }

    [STAThread]
    static void Main()
    {
        bool first;
        using (var one = new Mutex(true, "AFPUBLIC-launcher", out first))
        {
            if (!first) return;   // already open
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }   // TLS 1.2
            Application.EnableVisualStyles();
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = Math.Max(1f, g.DpiX / 96f);

            form = new Form
            {
                Text = "AFPUBLIC", ClientSize = new Size(P(420), P(150)), StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.None, AutoScaleMode = AutoScaleMode.None, BackColor = Bg, ShowInTaskbar = true
            };
            try { form.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            form.Paint += delegate(object s, PaintEventArgs e)
            {
                using (var p = new Pen(Edge)) e.Graphics.DrawRectangle(p, 0, 0, form.ClientSize.Width - 1, form.ClientSize.Height - 1);
            };

            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.png"))
                using (var i = new Bitmap(s))
                    form.Controls.Add(new PictureBox { Image = new Bitmap(i), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent, Location = new Point(P(22), P(20)), Size = new Size(P(48), P(48)) });
            }
            catch { }
            Text("AFPUBLIC", 22, true, Gold, 82, 16, 250, 32, ContentAlignment.MiddleLeft);
            versions = Text("", 13, false, Sub, 83, 47, 315, 20, ContentAlignment.MiddleLeft);
            swap = Text("", 12, false, Color.FromArgb(0x6c, 0xc4, 0xff), 290, 47, 110, 20, ContentAlignment.MiddleRight);
            status = Text("", 13, false, Color.White, 20, 92, 320, 20, ContentAlignment.MiddleLeft);
            percent = Text("", 13, false, Sub, 340, 92, 60, 20, ContentAlignment.MiddleRight);
            bar = new Bar { Location = new Point(P(22), P(118)), Size = new Size(P(376), P(6)), BackColor = Track, ForeColor = Gold };
            form.Controls.Add(bar);

            MouseEventHandler drag = delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(form.Handle, 0xA1, (IntPtr)2, IntPtr.Zero); }
            };
            form.MouseDown += drag;
            foreach (Control c in form.Controls) if (c != swap) c.MouseDown += drag;

            var close = Text("\u00d7", 20, false, Sub, 386, 6, 28, 28, ContentAlignment.MiddleCenter);
            close.Cursor = Cursors.Hand;
            close.Click += delegate { form.Close(); };
            close.BringToFront();

            swap.Cursor = Cursors.Hand;
            swap.Click += delegate { Switch(); };
            swap.BringToFront();
            pickSteam = Pick("Steam", 22, true);
            pickItch = Pick("itch.io", 216, false);

            form.FormClosing += delegate { closing = true; Abort(); };
            form.Shown += delegate
            {
                string choice = ReadChoice();
                if (choice == null) Ask(); else Go(choice == "steam");
            };
            Application.Run(form);
            GC.KeepAlive(one);
        }
    }
}

class Bar : Control
{
    int value;
    public int Value { get { return value; } set { this.value = Math.Max(0, Math.Min(100, value)); Invalidate(); } }
    public Bar() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true); }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        using (var b = new SolidBrush(ForeColor)) e.Graphics.FillRectangle(b, 0, 0, Width * value / 100, Height);
    }
}
