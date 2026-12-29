using System.IO.Compression;
using Wasm2Cs.Wasi;

namespace CsPython;

/// <summary>
/// The file systems a <see cref="Python"/> instance runs on (<see cref="PythonConfig.FileSystem"/>),
/// and the embedded standard library.
/// </summary>
/// <remarks>
/// The standard library is a trimmed CPython <c>Lib/</c> tree (no test suites, idlelib, tkinter,
/// ...) embedded in this assembly, so that an application does not have to ship it beside its
/// binary. The default file system serves it from memory; <see cref="ExtractStdlib"/> is the
/// alternative for an instance on the host file system.
/// </remarks>
public static class PythonFileSystem
{
    private readonly record struct StdlibEntry(string Name, bool IsDirectory, byte[] Data);

    // The zip is inflated once per process: every instance on the default file system needs the
    // whole tree, and filling a file system from the inflated bytes costs a fraction of inflating it.
    private static readonly Lazy<StdlibEntry[]> s_entries = new(LoadEntries);
    private static readonly Lazy<string> s_extracted = new(Extract);

    private static Stream OpenZip() => PythonWasm2Cs.PythonStdlib.OpenZip();

    private static StdlibEntry[] LoadEntries()
    {
        using var zip = new ZipArchive(OpenZip(), ZipArchiveMode.Read);
        var entries = new List<StdlibEntry>(zip.Entries.Count);
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith('/'))
            {
                entries.Add(new StdlibEntry(e.FullName, true, []));
                continue;
            }
            using var s = e.Open();
            var data = new byte[e.Length];
            s.ReadExactly(data);
            entries.Add(new StdlibEntry(e.FullName, false, data));
        }
        return [.. entries];
    }

    /// <summary>An empty in-memory file system. Separate ones share nothing.</summary>
    public static MemoryFileSystem NewMemory() => new();

    /// <summary>
    /// An in-memory file system pre-loaded with the embedded standard library at its root, ready
    /// to back an instance; <see cref="PythonConfig.StdlibDir"/> stays <c>/</c>. It is what a null
    /// <see cref="PythonConfig.FileSystem"/> gets; make one to add files of your own
    /// (<see cref="MemoryFileSystem.AddFile"/>) before the instance starts. Each call returns an
    /// independent file system with its own copy of every file.
    /// </summary>
    public static MemoryFileSystem NewStdlibMemory()
    {
        var fs = new MemoryFileSystem();
        foreach (var e in s_entries.Value)
        {
            if (e.IsDirectory) fs.AddDirectory(e.Name);
            else fs.AddFile(e.Name, e.Data);
        }
        return fs;
    }

    /// <summary>
    /// The host's whole file system: the guest sees the host's root, so an absolute path means
    /// the same inside and outside the instance. This is how the <c>python</c> command behaves.
    /// </summary>
    /// <remarks>
    /// On Windows, where there is no single root, the guest's root holds one directory per drive,
    /// named by its letter in lower case: <c>C:\Users\me</c> is <c>/c/Users/me</c> to the guest.
    /// <see cref="GuestPath"/> gives the guest's path of a host path on either kind of system.
    /// </remarks>
    public static IWasiFileSystem Host() => OperatingSystem.IsWindows() ? new DriveFileSystem() : new HostFileSystem("/");

    /// <summary>
    /// The path the guest uses, on <see cref="Host"/>, for the host path <paramref name="hostPath"/>
    /// (made full first): the same path where the host has one root, and <c>/c/Users/me</c> for
    /// <c>C:\Users\me</c> on Windows.
    /// </summary>
    /// <exception cref="ArgumentException">On Windows, the path is not on a drive with a letter (a UNC path, for one).</exception>
    public static string GuestPath(string hostPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(hostPath);
        string full = Path.GetFullPath(hostPath);
        return OperatingSystem.IsWindows() ? DriveFileSystem.GuestPath(full) : full;
    }

    /// <summary>The host file system scoped to <paramref name="directory"/>: it becomes the guest's root, and nothing outside it is reachable.</summary>
    public static IWasiFileSystem HostDirectory(string directory) => new HostFileSystem(directory);

    /// <summary>
    /// Unpacks the embedded standard library into a new temporary directory, once per process,
    /// and returns its path on the host; later calls return the same path. With <see cref="Host"/>,
    /// pass its <see cref="GuestPath"/> as <see cref="PythonConfig.StdlibDir"/>. The directory is
    /// not removed.
    /// </summary>
    public static string ExtractStdlib() => s_extracted.Value;

    private static string Extract()
    {
        string dir = Directory.CreateTempSubdirectory("cs-python-stdlib-").FullName;
        string prefix = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
        using var zip = new ZipArchive(OpenZip(), ZipArchiveMode.Read);
        foreach (var e in zip.Entries)
        {
            string target = Path.GetFullPath(Path.Combine(dir, e.FullName));
            // An entry must stay under the directory.
            if (!target.StartsWith(prefix, StringComparison.Ordinal) && target != dir)
                throw new InvalidDataException($"python: illegal path in the embedded standard library: \"{e.FullName}\"");
            if (e.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var src = e.Open();
            using var dst = new FileStream(target, FileMode.Create, FileAccess.Write);
            src.CopyTo(dst);
        }
        return dir;
    }
}
