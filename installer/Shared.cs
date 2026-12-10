// Shared by the setup program and the installed launcher (C# 5, .NET Framework 4.x).
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

static class App
{
    public const string Name = "Cab Ride";
    public static string Version { get { return Config.Version; } }   // set by build.py
    public const string LauncherExe = "CabRide.exe";
    public const string GameDir = "game";
    public const string FileList = "installed-files.txt";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CabRide";

    // Per-user install: no administrator rights needed.
    public static string DefaultInstallDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Name); }
    }
    public static string StartMenuShortcut
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"); }
    }
    public static string DesktopShortcut
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Name + ".lnk"); }
    }

    public static void CreateShortcut(string lnk, string target, string workDir, string description)
    {
        Type shellType = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(shellType);
        try
        {
            object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            try
            {
                Type t = sc.GetType();
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
                t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { description });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            }
            finally { Marshal.FinalReleaseComObject(sc); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    // Entry in Settings > Apps (and Control Panel > Programs) with an Uninstall button.
    public static void Register(string dir, long bytes)
    {
        string exe = Path.Combine(dir, LauncherExe);
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", Name);
            k.SetValue("DisplayVersion", Version);
            k.SetValue("DisplayIcon", exe + ",0");
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", "\"" + exe + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + exe + "\" /uninstall /S");
            k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
    }

    public static string RegisteredDir()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(UninstallKey))
        {
            if (k == null) return null;
            string d = k.GetValue("InstallLocation") as string;
            return string.IsNullOrEmpty(d) ? null : d;
        }
    }

    // A file the game window still has open cannot be replaced or removed.
    public static string FirstFileInUse(string dir)
    {
        string game = Path.Combine(dir, GameDir);
        if (!Directory.Exists(game)) return null;
        foreach (string f in Directory.GetFiles(game))
        {
            try { using (new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } }
            catch (IOException) { return f; }
            catch (UnauthorizedAccessException) { return f; }
        }
        return null;
    }

    public static bool HasArg(string[] args, string name)
    {
        foreach (string a in args) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static string ArgValue(string[] args, string prefix)
    {
        foreach (string a in args)
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return a.Substring(prefix.Length).Trim('"');
        return null;
    }
}
