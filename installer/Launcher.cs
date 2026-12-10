// CabRide.exe: installed next to the game. Opens the game in its own browser window, and
// removes Cab Ride again when started with /uninstall (what Settings > Apps runs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Cab Ride")]
[assembly: AssemblyProduct("Cab Ride")]
[assembly: AssemblyDescription("Drive the recorded track from the driver's cab")]

static class Launcher
{
    [STAThread]
    static int Main(string[] args)
    {
        string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        bool silent = App.HasArg(args, "/S");
        if (App.HasArg(args, "/uninstall")) return Uninstall(dir, silent);

        string page = Path.Combine(dir, App.GameDir, "index.html");
        if (!File.Exists(page))
        {
            MessageBox.Show("The game files are missing. Please install Cab Ride again.", App.Name,
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        string url = new Uri(page).AbsoluteUri;
        string browser = FindBrowser();
        ProcessStartInfo psi = browser != null
            ? new ProcessStartInfo(browser, "--app=\"" + url + "\" --start-maximized")
            : new ProcessStartInfo(page);      // no Edge or Chrome: the default browser opens the page
        psi.UseShellExecute = browser == null;

        string print = App.ArgValue(args, "/print=");   // for testing: write the command, start nothing
        if (print != null)
        {
            File.WriteAllText(print, (browser ?? "(default browser)") + " " + psi.Arguments);
            return 0;
        }
        try { Process.Start(psi); }
        catch (Exception e)
        {
            MessageBox.Show("Could not open the game window:\n" + e.Message, App.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        return 0;
    }

    // Edge comes with Windows; Chrome works the same way. Both can open a page as an app window.
    static string FindBrowser()
    {
        string[] exes = { "msedge.exe", "chrome.exe" };
        foreach (string exe in exes)
        {
            foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using (RegistryKey k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe))
                {
                    string p = k == null ? null : k.GetValue(null) as string;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p.Trim('"'))) return p.Trim('"');
                }
            }
        }
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] guesses = {
            Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
        };
        foreach (string g in guesses) if (File.Exists(g)) return g;
        return null;
    }

    static int Uninstall(string dir, bool silent)
    {
        if (!silent && MessageBox.Show("Remove Cab Ride from this computer?", App.Name + " Uninstall",
                                       MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return 0;
        string busy = App.FirstFileInUse(dir);
        if (busy != null)
        {
            if (!silent)
                MessageBox.Show("Cab Ride is still open. Close the game window, then try again.", App.Name + " Uninstall",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }

        foreach (string lnk in new[] { App.StartMenuShortcut, App.DesktopShortcut })
            if (File.Exists(lnk)) File.Delete(lnk);
        App.Unregister();

        // Delete exactly the files setup installed, then the folders if they are empty.
        string self = Path.Combine(dir, App.LauncherExe);
        string list = Path.Combine(dir, App.FileList);
        var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(list))
        {
            foreach (string rel in File.ReadAllLines(list))
            {
                if (rel.Length == 0 || rel.Contains("..") || Path.IsPathRooted(rel)) continue;
                string f = Path.Combine(dir, rel);
                string parent = Path.GetDirectoryName(f);
                if (!string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) folders.Add(parent);
                if (string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) continue;   // removed below
                try { if (File.Exists(f)) File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            try { File.Delete(list); } catch (IOException) { }
        }
        foreach (string d in folders)
            try { if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0) Directory.Delete(d); } catch (IOException) { }

        // This program cannot delete itself while running: a hidden command does it a moment later.
        string cmd = string.Format("/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{0}\" & rmdir \"{1}\"", self, dir);
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), cmd);
        psi.CreateNoWindow = true;
        psi.UseShellExecute = false;
        psi.WorkingDirectory = Path.GetTempPath();
        Process.Start(psi);

        if (!silent)
            MessageBox.Show("Cab Ride has been removed.", App.Name + " Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }
}
