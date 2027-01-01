using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SyncthingPause.Tests;

/// <summary>
/// Windows runs Photos.exe next to a folder called Photos when it is asked to open "...\Photos".
/// With a separator at the end it opens the folder.
/// </summary>
[TestClass]
public class OpenFolderPathTests
{
    [TestMethod]
    [DataRow(@"C:\Sync\Photos", @"C:\Sync\Photos\")]
    [DataRow(@"C:\Sync\Photos\", @"C:\Sync\Photos\")]
    [DataRow("C:/Sync/Photos/", "C:/Sync/Photos/")]
    [DataRow(@"D:\", @"D:\")]
    [DataRow(@"C:\Sync\My Photos.2026", @"C:\Sync\My Photos.2026\")]
    public void FolderPath_EndsWithASeparator(string path, string expected)
        => Assert.AreEqual(expected, TrayApplicationContext.FolderPathForShell(path));
}
