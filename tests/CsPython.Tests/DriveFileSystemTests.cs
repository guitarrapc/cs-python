using Wasm2Cs.Wasi;
using Xunit;

namespace CsPython.Tests;

/// <summary>
/// The file system that <see cref="PythonFileSystem.Host"/> gives on Windows, on any host: two
/// temporary directories stand in for the drives c and d.
/// </summary>
public sealed class DriveFileSystemTests : PythonTestBase
{
    private readonly string _c = Directory.CreateTempSubdirectory("cs-python-drive-c-").FullName;
    private readonly string _d = Directory.CreateTempSubdirectory("cs-python-drive-d-").FullName;

    private DriveFileSystem NewDrives() => new(letter => letter switch { 'c' => _c, 'd' => _d, _ => null }, () => ['c', 'd']);

    protected override void Cleanup()
    {
        Directory.Delete(_c, true);
        Directory.Delete(_d, true);
    }

    [Fact]
    public void RootListsTheDrives()
    {
        using var fs = NewDrives();
        Assert.Equal(WasiErrno.Success, fs.Stat("", out var root));
        Assert.Equal(WasiFileType.Directory, root.Type);
        Assert.Equal(WasiErrno.Success, fs.ReadDirectory("", out var entries));
        Assert.Equal(["c", "d"], entries.Select(e => e.Name));
        Assert.All(entries, e => Assert.Equal(WasiFileType.Directory, e.Type));
        Assert.Equal(WasiErrno.Success, fs.Stat("c", out var drive));
        Assert.Equal(WasiFileType.Directory, drive.Type);
    }

    [Fact]
    public void PathsGoToTheirDrive()
    {
        File.WriteAllText(Path.Combine(_c, "on-c.txt"), "c");
        Directory.CreateDirectory(Path.Combine(_d, "sub"));
        File.WriteAllText(Path.Combine(_d, "sub", "on-d.txt"), "d");
        using var fs = NewDrives();
        Assert.Equal(WasiErrno.Success, fs.Stat("c/on-c.txt", out var stat));
        Assert.Equal(WasiFileType.RegularFile, stat.Type);
        Assert.Equal(WasiErrno.Success, fs.Stat("d/sub/on-d.txt", out _));
        // The same drive under its other spelling, as names on a Windows volume are.
        Assert.Equal(WasiErrno.Success, fs.Stat("C/on-c.txt", out _));
        Assert.Equal(WasiErrno.NoEnt, fs.Stat("d/on-c.txt", out _));
        Assert.Equal(WasiErrno.Success, fs.ReadDirectory("d", out var entries));
        Assert.Equal(["sub"], entries.Select(e => e.Name));
        Assert.Equal(WasiErrno.Success, fs.CreateDirectory("c/made"));
        Assert.True(Directory.Exists(Path.Combine(_c, "made")));
    }

    [Fact]
    public void WhatIsNoDriveIsMissing()
    {
        using var fs = NewDrives();
        Assert.Equal(WasiErrno.NoEnt, fs.Stat("e", out _));
        Assert.Equal(WasiErrno.NoEnt, fs.Stat("e/file", out _));
        Assert.Equal(WasiErrno.NoEnt, fs.Stat("etc/passwd", out _));
        Assert.Equal(WasiErrno.NoEnt, fs.OpenFile("etc/passwd", WasiOpenFlags.Read, out _));
        Assert.Equal(WasiErrno.NoEnt, fs.ReadDirectory("cc", out _));
    }

    [Fact]
    public void TheRootAndTheDrivesDoNotChange()
    {
        File.WriteAllText(Path.Combine(_c, "file.txt"), "x");
        using var fs = NewDrives();
        Assert.Equal(WasiErrno.Perm, fs.CreateDirectory("new"));
        Assert.Equal(WasiErrno.Exist, fs.CreateDirectory("c"));
        Assert.Equal(WasiErrno.Perm, fs.RemoveDirectory("c"));
        Assert.Equal(WasiErrno.Perm, fs.Unlink("c"));
        Assert.Equal(WasiErrno.Perm, fs.Rename("c", "e"));
        Assert.Equal(WasiErrno.Perm, fs.Rename("c/file.txt", "file.txt"));
        Assert.Equal(WasiErrno.IsDir, fs.OpenFile("c", WasiOpenFlags.Read, out _));
        Assert.Equal(WasiErrno.IsDir, fs.OpenFile("", WasiOpenFlags.Read, out _));
        Assert.True(Directory.Exists(_c));
        Assert.True(File.Exists(Path.Combine(_c, "file.txt")));
    }

    [Fact]
    public void NothingMovesBetweenDrives()
    {
        File.WriteAllText(Path.Combine(_c, "file.txt"), "x");
        using var fs = NewDrives();
        Assert.Equal(WasiErrno.Xdev, fs.Rename("c/file.txt", "d/file.txt"));
        Assert.Equal(WasiErrno.Xdev, fs.Link("c/file.txt", "d/link.txt"));
        Assert.Equal(WasiErrno.Success, fs.Rename("c/file.txt", "c/renamed.txt"));
        Assert.True(File.Exists(Path.Combine(_c, "renamed.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(_d));
    }

    [Theory]
    [InlineData(@"C:\Users\me\file.txt", "/c/Users/me/file.txt")]
    [InlineData(@"D:\a\repo", "/d/a/repo")]
    [InlineData(@"d:\a\repo\", "/d/a/repo")]
    [InlineData(@"C:\", "/c")]
    [InlineData("C:/Temp/x", "/c/Temp/x")]
    public void GuestPathOfAWindowsPath(string host, string guest) => Assert.Equal(guest, DriveFileSystem.GuestPath(host));

    [Theory]
    [InlineData(@"\\server\share\file.txt")]
    [InlineData(@"\\?\C:\file.txt")]
    [InlineData("relative")]
    public void GuestPathRefusesWhatHasNoDriveLetter(string host) => Assert.Throws<ArgumentException>(() => DriveFileSystem.GuestPath(host));

    /// <summary>The interpreter on two drives: its standard library on one, a program's files on the other.</summary>
    [Fact]
    public void PythonRunsAcrossDrives()
    {
        string stdlib = Path.Combine(_c, "stdlib");
        CopyDirectory(PythonFileSystem.ExtractStdlib(), stdlib);
        File.WriteAllText(Path.Combine(_d, "data.txt"), "from-d");
        using var fs = NewDrives();
        var p = NewPy(new PythonConfig { FileSystem = fs, StdlibDir = "/c/stdlib" });
        Assert.Equal("'from-d'", EvalRepr(p, "open('/d/data.txt').read()"));
        Assert.Equal("['c', 'd']", EvalRepr(p, "sorted(__import__('os').listdir('/'))"));
        MustEval(p, "open('/d/out.txt', 'w').write('written')");
        Assert.Equal("written", File.ReadAllText(Path.Combine(_d, "out.txt")));
        Assert.Contains("FileNotFoundError", PyTry(p, "open('/etc/passwd').read()"));
        Assert.Contains("Error", PyTry(p, "__import__('os').rename('/d/data.txt', '/c/data.txt')"));
        Assert.True(File.Exists(Path.Combine(_d, "data.txt")));
    }

    /// <summary>
    /// Copies the extracted standard library, without the bytecode caches: other tests run
    /// Python on that directory meanwhile and write them.
    /// </summary>
    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(from, file);
            if (relative.Contains("__pycache__", StringComparison.Ordinal)) continue;
            string target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
