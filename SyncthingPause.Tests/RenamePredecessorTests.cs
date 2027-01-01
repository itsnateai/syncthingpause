using System.Diagnostics;
using System.Reflection;

namespace SyncthingPause.Tests;

/// <summary>
/// Until v3.0.0 this app was called SyncthingTray, so a first start closes a leftover old copy and removes its
/// startup shortcut. Another developer's well-known Syncthing Tray has the same program name and must be left alone.
/// </summary>
[TestClass]
public class RenamePredecessorTests
{
    private string _dir = "";

    [TestInitialize]
    public void Setup() => _dir = Directory.CreateTempSubdirectory("SyncthingPause-rename-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_dir, recursive: true);

    /// <summary>Starts a harmless Windows program under the name SyncthingTray.exe. It ends by itself after 30 seconds.</summary>
    private Process StartSyncthingTray(out string exe)
    {
        exe = Path.Combine(_dir, "SyncthingTray.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        return Process.Start(new ProcessStartInfo(exe, "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
    }

    private static void Stop(Process p)
    {
        if (!p.HasExited) p.Kill();
        p.WaitForExit();
    }

    [TestMethod]
    public void AnotherDevelopersSyncthingTray_IsLeftRunning()
    {
        using var other = StartSyncthingTray(out _);
        try
        {
            Program.KillRenamePredecessor();
            Assert.IsFalse(other.WaitForExit(500), "SyncthingPause closed a program that isn't ours");
        }
        finally { Stop(other); }
    }

    [TestMethod]
    public void OurOldCopy_IsStillClosed()
    {
        using var old = StartSyncthingTray(out string exe);
        try
        {
            Program.KillRenamePredecessor(path => string.Equals(path, exe, StringComparison.OrdinalIgnoreCase));
            Assert.IsTrue(old.WaitForExit(3000), "the old copy has to go, or both would control Syncthing");
        }
        finally { Stop(old); }
    }

    [TestMethod]
    [DataRow("", DisplayName = "made by hand")]
    [DataRow("Tray application for Syncthing", DisplayName = "made by an installer")]
    public void AnotherDevelopersShortcut_IsKept(string description)
    {
        string lnk = MakeShortcut(description);
        StartupShortcut.CleanupRenamePredecessorLnk(lnk);
        Assert.IsTrue(File.Exists(lnk), "SyncthingPause deleted a startup shortcut that isn't ours");
    }

    [TestMethod]
    public void OurOldShortcut_IsRemoved_EvenIfItsProgramIsGone()
    {
        string lnk = MakeShortcut("SyncthingTray");   // what every version of ours wrote
        Assert.IsFalse(File.Exists(Path.Combine(_dir, "SyncthingTray.exe")));
        StartupShortcut.CleanupRenamePredecessorLnk(lnk);
        Assert.IsFalse(File.Exists(lnk));
    }

    private string MakeShortcut(string description)
    {
        string lnk = Path.Combine(_dir, "SyncthingTray.lnk");
        var shellType = Type.GetTypeFromProgID("WScript.Shell")!;
        object shell = Activator.CreateInstance(shellType)!;
        object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [lnk])!;
        void Set(string name, string value) => shortcut.GetType().InvokeMember(name, BindingFlags.SetProperty, null, shortcut, [value]);
        Set("TargetPath", Path.Combine(_dir, "SyncthingTray.exe"));
        Set("Description", description);
        shortcut.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        return lnk;
    }
}
