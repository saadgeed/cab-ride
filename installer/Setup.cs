// CabRide-Setup.exe. Two builds of this program (see build.py):
//  - small: downloads the game files (CabRide-files.bin) from the GitHub release named in
//    Config.cs, checks them against the SHA-256 it was built with, then installs them;
//  - offline: the game files are appended to the program itself.
// Either way it copies the files to a per-user folder and adds Start menu / desktop shortcuts
// and an entry in Settings > Apps.
//
//   CabRide-Setup.exe                                 install with a window
//   CabRide-Setup.exe /S [/D=folder] [/nodesktop]     silent install (exit code 0 = done)
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Cab Ride Setup")]
[assembly: AssemblyProduct("Cab Ride")]
[assembly: AssemblyDescription("Installs Cab Ride")]

// Layout of the game files: for each file  [int32 name length][UTF-8 name][int64 size][bytes],
// then a 28-byte trailer  [int64 start of the data][int32 file count][int64 total bytes]["CABRIDE1"].
class Payload
{
    public class Entry { public string Name; public long Offset; public long Size; }
    public readonly List<Entry> Entries = new List<Entry>();
    public long TotalBytes;
    public string File;

    public static Payload Read(string file)
    {
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (fs.Length < 28) return null;
            var br = new BinaryReader(fs);
            fs.Seek(-28, SeekOrigin.End);
            long start = br.ReadInt64();
            int count = br.ReadInt32();
            long total = br.ReadInt64();
            if (Encoding.ASCII.GetString(br.ReadBytes(8)) != "CABRIDE1") return null;
            var p = new Payload { File = file, TotalBytes = total };
            fs.Seek(start, SeekOrigin.Begin);
            for (int i = 0; i < count; i++)
            {
                string name = Encoding.UTF8.GetString(br.ReadBytes(br.ReadInt32()));
                long size = br.ReadInt64();
                if (name.Contains("..") || Path.IsPathRooted(name) || size < 0 || fs.Position + size > fs.Length - 28)
                    throw new InvalidDataException("The game files are damaged. Please run setup again.");
                p.Entries.Add(new Entry { Name = name, Offset = fs.Position, Size = size });
                fs.Seek(size, SeekOrigin.Current);
            }
            return p;
        }
    }
}

static class Downloader
{
    // Downloads the game files to %TEMP% and returns the file once its SHA-256 matches the one this
    // setup was built with. A download that broke off (or was cancelled) is continued next time.
    public static string Fetch(Action<long, long> progress, Action<string> status, Func<bool> cancelled)
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
        string file = Path.Combine(Path.GetTempPath(), "CabRide-files-" + Config.PayloadSha256.Substring(0, 12) + ".bin");
        string part = file + ".part";
        if (File.Exists(file))
        {
            status("Checking the files downloaded earlier...");
            if (Hash(file) == Config.PayloadSha256) return file;
            File.Delete(file);
        }
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Download(part, progress, cancelled);
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r != null && (r.StatusCode == HttpStatusCode.NotFound || r.StatusCode == HttpStatusCode.Forbidden))
                    throw new IOException("The game files were not found on GitHub (" + (int)r.StatusCode + "). " +
                                          "The download page may have moved: get the latest setup from the project page.");
                if (cancelled()) throw new OperationCanceledException();
                if (attempt >= 4) throw new IOException("Could not download the game files from GitHub: " + e.Message +
                                                        "\nCheck the internet connection and click Install again; it carries on where it stopped.");
                status("Connection lost, trying again...");
                Thread.Sleep(2000 * attempt);
                continue;
            }
            status("Checking the download...");
            if (Hash(part) == Config.PayloadSha256)
            {
                File.Move(part, file);
                return file;
            }
            File.Delete(part);
            if (attempt >= 2) throw new InvalidDataException("The downloaded game files are damaged. Please run setup again.");
            status("The download was damaged, starting it again...");
        }
    }

    static void Download(string part, Action<long, long> progress, Func<bool> cancelled)
    {
        long size = Config.PayloadSize;
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > size) { File.Delete(part); have = 0; }
        if (have == size) return;
        var req = (HttpWebRequest)WebRequest.Create(Config.PayloadUrl);
        req.UserAgent = "CabRide-Setup/" + Config.Version;
        req.Timeout = 30000;
        req.ReadWriteTimeout = 60000;
        if (req.Proxy != null) req.Proxy.Credentials = CredentialCache.DefaultCredentials;   // company proxies
        if (have > 0) req.AddRange(have);
        using (var resp = (HttpWebResponse)req.GetResponse())
        {
            bool resumed = resp.StatusCode == HttpStatusCode.PartialContent;
            if (!resumed) have = 0;
            using (Stream src = resp.GetResponseStream())
            using (var dst = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[256 * 1024];
                int n;
                if (progress != null) progress(have, size);
                while (true)
                {
                    try { n = src.Read(buf, 0, buf.Length); }
                    catch (IOException e) { throw new WebException("the connection was lost", e); }   // retried, not a disk error
                    if (n <= 0) break;
                    if (cancelled()) throw new OperationCanceledException();
                    dst.Write(buf, 0, n);
                    have += n;
                    if (progress != null) progress(have, size);
                }
            }
        }
        if (have < size) throw new WebException("the download stopped early");
    }

    static string Hash(string file)
    {
        using (var sha = SHA256.Create())
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
    }
}

static class Installer
{
    public static void Install(Payload p, string dir, bool desktop, Action<long, long> progress)
    {
        Directory.CreateDirectory(dir);
        var installed = new List<string>();
        var buf = new byte[1 << 20];
        long done = 0;
        using (var src = new FileStream(p.File, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            foreach (Payload.Entry e in p.Entries)
            {
                string rel = e.Name.Replace('/', '\\');
                string dest = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                string part = dest + ".part";
                src.Seek(e.Offset, SeekOrigin.Begin);
                using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    long left = e.Size;
                    while (left > 0)
                    {
                        int n = src.Read(buf, 0, (int)Math.Min(buf.Length, left));
                        if (n <= 0) throw new EndOfStreamException("The game files are damaged. Please run setup again.");
                        dst.Write(buf, 0, n);
                        left -= n;
                        done += n;
                        if (progress != null) progress(done, p.TotalBytes);
                    }
                }
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(part, dest);
                installed.Add(rel);
            }
        }
        installed.Add(App.FileList);
        File.WriteAllLines(Path.Combine(dir, App.FileList), installed.ToArray());

        string exe = Path.Combine(dir, App.LauncherExe);
        const string about = "Drive the recorded track from the driver's cab";
        App.CreateShortcut(App.StartMenuShortcut, exe, dir, about);
        if (desktop) App.CreateShortcut(App.DesktopShortcut, exe, dir, about);
        App.Register(dir, p.TotalBytes);
    }

    // Reasons not to start, as a message for the user (null = fine).
    public static string Check(string dir, bool download)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathRooted(dir)) return "Please choose a full folder path, such as C:\\Games\\Cab Ride.";
        var need = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            need[Path.GetPathRoot(Path.GetFullPath(dir))] = Config.InstallBytes;
            if (download)
            {
                string tmp = Path.GetPathRoot(Path.GetTempPath());
                long have;
                need.TryGetValue(tmp, out have);
                need[tmp] = have + Config.PayloadSize;
            }
            foreach (KeyValuePair<string, long> kv in need)
            {
                var drive = new DriveInfo(kv.Key);
                if (drive.IsReady && drive.AvailableFreeSpace < kv.Value + (20L << 20))
                    return string.Format("There is not enough free space on {0} ({1} MB needed).", drive.Name, (kv.Value >> 20) + 20);
            }
        }
        catch (ArgumentException) { }   // network paths: let the copy find out
        if (App.FirstFileInUse(dir) != null) return "Cab Ride is open. Close the game window, then click Install again.";
        return null;
    }
}

class SetupForm : Form
{
    readonly Payload payload;           // null: download the game files first
    readonly bool download;
    readonly TextBox dirBox = new TextBox();
    readonly Button browseBtn = new Button(), installBtn = new Button(), cancelBtn = new Button();
    readonly CheckBox desktopBox = new CheckBox(), launchBox = new CheckBox();
    readonly ProgressBar bar = new ProgressBar();
    readonly Label status = new Label(), info = new Label();
    readonly BackgroundWorker worker = new BackgroundWorker();
    bool busy, finished, wantDesktop, installing, closeWhenStopped;
    string installedDir;

    public SetupForm(Payload p)
    {
        payload = p;
        download = p == null;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9F);
        Text = App.Name + " Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 330);
        BackColor = Color.White;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

        var banner = new Panel { Dock = DockStyle.Top, Height = 84, BackColor = Color.FromArgb(18, 32, 56) };
        var logo = new PictureBox { Bounds = new Rectangle(22, 14, 56, 56), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
            if (s != null) logo.Image = Image.FromStream(s);
        var title = new Label { Text = App.Name, Font = new Font("Segoe UI Semibold", 18F), ForeColor = Color.White,
                                AutoSize = true, Location = new Point(90, 12), BackColor = Color.Transparent };
        var sub = new Label { Text = "Drive the recorded track from the driver's cab", ForeColor = Color.FromArgb(176, 196, 222),
                              AutoSize = true, Location = new Point(93, 50), BackColor = Color.Transparent };
        banner.Controls.AddRange(new Control[] { logo, title, sub });

        var dirLabel = new Label { Text = "Install to:", AutoSize = true, Location = new Point(24, 104) };
        dirBox.Bounds = new Rectangle(24, 126, 380, 23);
        dirBox.Text = App.RegisteredDir() ?? App.DefaultInstallDir;
        browseBtn.Text = "Browse...";
        browseBtn.Bounds = new Rectangle(412, 125, 84, 26);
        browseBtn.Click += delegate { Browse(); };

        desktopBox.Text = "Create a desktop shortcut";
        desktopBox.Checked = true;
        desktopBox.AutoSize = true;
        desktopBox.Location = new Point(26, 162);

        long mb = (Config.InstallBytes + (1 << 19)) >> 20;
        info.Text = download
            ? string.Format("Downloads the game ({0} MB) from GitHub and installs it.\nNo administrator rights needed.", mb)
            : string.Format("Uses about {0} MB of disk space. No administrator rights needed.", mb);
        info.ForeColor = Color.FromArgb(96, 96, 96);
        info.Bounds = new Rectangle(24, 188, 472, 36);

        bar.Bounds = new Rectangle(24, 228, 472, 18);
        bar.Maximum = 1000;
        bar.Visible = false;
        status.Bounds = new Rectangle(24, 252, 472, 22);

        var line = new Label { BorderStyle = BorderStyle.Fixed3D, Bounds = new Rectangle(0, 282, 520, 2) };
        installBtn.Text = "Install";
        installBtn.Bounds = new Rectangle(316, 292, 88, 28);
        installBtn.Click += delegate { if (finished) Finish(); else StartInstall(); };
        cancelBtn.Text = "Cancel";
        cancelBtn.Bounds = new Rectangle(412, 292, 84, 28);
        cancelBtn.Click += delegate { if (busy) StopDownload(false); else Close(); };
        launchBox.Text = "Start " + App.Name + " now";
        launchBox.Checked = true;
        launchBox.AutoSize = true;
        launchBox.Location = new Point(26, 297);
        launchBox.Visible = false;

        Controls.AddRange(new Control[] { banner, dirLabel, dirBox, browseBtn, desktopBox, info, bar, status, line,
                                          installBtn, cancelBtn, launchBox });
        AcceptButton = installBtn;
        ActiveControl = installBtn;
        ResumeLayout(false);
        PerformLayout();

        worker.WorkerReportsProgress = true;
        worker.WorkerSupportsCancellation = true;
        worker.DoWork += (o, e) =>
        {
            Payload p2 = payload;
            string fetched = null;
            int last = -1;
            if (download)
            {
                // download: 0..950 of the bar, install: 950..1000
                fetched = Downloader.Fetch(
                    (d, t) =>
                    {
                        int k = (int)(d * 950 / Math.Max(1, t));
                        if (k != last) { last = k; worker.ReportProgress(k, string.Format("Downloading the game from GitHub...  {0} of {1} MB", d >> 20, t >> 20)); }
                    },
                    s => worker.ReportProgress(Math.Max(0, last), s),
                    () => worker.CancellationPending);
                p2 = Payload.Read(fetched);
                if (p2 == null) throw new InvalidDataException("The downloaded game files are damaged. Please run setup again.");
            }
            worker.ReportProgress(download ? 950 : 0, "INSTALL");
            int lo = download ? 950 : 0;
            Installer.Install(p2, (string)e.Argument, wantDesktop, (d, t) =>
            {
                int k = lo + (int)(d * (1000 - lo) / Math.Max(1, t));
                if (k != last) { last = k; worker.ReportProgress(k); }
            });
            if (fetched != null) try { File.Delete(fetched); } catch (IOException) { }
        };
        worker.ProgressChanged += (o, e) =>
        {
            bar.Value = Math.Max(0, Math.Min(1000, e.ProgressPercentage));
            string s = e.UserState as string;
            if (s == "INSTALL") { installing = true; cancelBtn.Enabled = false; status.Text = "Installing..."; }
            else if (s != null) status.Text = s;
        };
        worker.RunWorkerCompleted += (o, e) =>
        {
            busy = installing = false;
            if (e.Error is OperationCanceledException || e.Cancelled)
            {
                SetInputs(true);
                status.Text = "Download paused. Click Install to carry on where it stopped.";
                if (closeWhenStopped) Close();
                return;
            }
            if (e.Error != null)
            {
                SetInputs(true);
                bar.Visible = false;
                status.Text = "";
                MessageBox.Show(this, "Setup could not finish:\n" + e.Error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                if (closeWhenStopped) Close();
                return;
            }
            ShowFinished();
        };
    }

    void Browse()
    {
        using (var dlg = new FolderBrowserDialog { Description = "Choose where to install " + App.Name, ShowNewFolderButton = true })
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            string d = dlg.SelectedPath;
            if (!d.TrimEnd('\\').EndsWith(App.Name, StringComparison.OrdinalIgnoreCase)) d = Path.Combine(d, App.Name);
            dirBox.Text = d;
        }
    }

    void SetInputs(bool on)
    {
        dirBox.Enabled = browseBtn.Enabled = desktopBox.Enabled = installBtn.Enabled = on;
        cancelBtn.Enabled = true;
    }

    void StartInstall()
    {
        string dir = dirBox.Text.Trim().TrimEnd('\\');
        string problem = Installer.Check(dir, download);
        if (problem != null) { MessageBox.Show(this, problem, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        installedDir = dir;
        wantDesktop = desktopBox.Checked;
        busy = true;
        SetInputs(false);
        cancelBtn.Enabled = download;   // a download can be stopped, the short copy cannot
        bar.Value = 0;
        bar.Visible = true;
        status.Text = download ? "Connecting to GitHub..." : "Installing...";
        worker.RunWorkerAsync(dir);
    }

    void StopDownload(bool thenClose)
    {
        if (installing) return;
        closeWhenStopped = thenClose;
        status.Text = "Stopping...";
        cancelBtn.Enabled = false;
        worker.CancelAsync();
    }

    public void ShowFinished()
    {
        finished = true;
        bar.Visible = true;
        bar.Value = 1000;
        status.Text = App.Name + " is installed. Find it in the Start menu" + (desktopBox.Checked ? " or on the desktop." : ".");
        dirBox.Enabled = browseBtn.Enabled = desktopBox.Enabled = false;
        cancelBtn.Visible = false;
        installBtn.Enabled = true;
        installBtn.Text = "Finish";
        installBtn.Left = cancelBtn.Left;
        launchBox.Visible = true;
    }

    void Finish()
    {
        if (launchBox.Checked && installedDir != null)
        {
            try { Process.Start(new ProcessStartInfo(Path.Combine(installedDir, App.LauncherExe)) { WorkingDirectory = installedDir }); }
            catch (Exception e) { MessageBox.Show(this, "Could not start " + App.Name + ":\n" + e.Message, Text); }
        }
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;                // stop the download first; let a running copy finish
            StopDownload(true);
        }
        base.OnFormClosing(e);
    }

    // For checking the layout without installing: draws the window (busy and finished too) to PNG files.
    public static void Snapshot(Payload p, string png)
    {
        using (var f = new SetupForm(p) { Opacity = 0, ShowInTaskbar = false })
        {
            f.Show();
            Application.DoEvents();
            Save(f, png);
            f.bar.Visible = true;
            f.bar.Value = 420;
            f.status.Text = "Downloading the game from GitHub...  67 of 160 MB";
            Application.DoEvents();
            Save(f, Path.ChangeExtension(png, null) + "_busy.png");
            f.ShowFinished();
            Application.DoEvents();
            Save(f, Path.ChangeExtension(png, null) + "_done.png");
            f.Close();
        }
    }
    static void Save(Form f, string png)
    {
        using (var bmp = new Bitmap(f.Width, f.Height))
        {
            f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
            bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool silent = App.HasArg(args, "/S");
        Payload p;
        try { p = Payload.Read(Application.ExecutablePath); }
        catch (Exception e) { return Fail(silent, e.Message); }
        if (p == null && string.IsNullOrEmpty(Config.PayloadUrl))
            return Fail(silent, "This setup file has no game files in it. Please download it again.");

        string shot = App.ArgValue(args, "/snapshot=");
        if (shot != null) { SetupForm.Snapshot(p, shot); return 0; }

        if (silent)
        {
            string dir = (App.ArgValue(args, "/D=") ?? App.RegisteredDir() ?? App.DefaultInstallDir).TrimEnd('\\');
            string problem = Installer.Check(dir, p == null);
            if (problem != null) return Fail(true, problem);
            try
            {
                string fetched = null;
                if (p == null)
                {
                    fetched = Downloader.Fetch(null, delegate { }, () => false);
                    p = Payload.Read(fetched);
                    if (p == null) return Fail(true, "The downloaded game files are damaged. Please run setup again.");
                }
                Installer.Install(p, dir, !App.HasArg(args, "/nodesktop"), null);
                if (fetched != null) File.Delete(fetched);
            }
            catch (Exception e) { return Fail(true, e.Message); }
            return 0;
        }
        Application.Run(new SetupForm(p));
        return 0;
    }

    static int Fail(bool silent, string message)
    {
        if (silent) File.WriteAllText(Path.Combine(Path.GetTempPath(), "CabRide-Setup.log"), message);
        else MessageBox.Show(message, App.Name + " Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return 1;
    }
}
