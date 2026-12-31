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
    private readonly record struct StdlibEntry(string Name, bool IsDirectory, byte[] Data, DateTimeOffset Modified);

    // The zip is inflated once per process: every instance on the default file system needs the
    // whole tree, and filling a file system from the inflated bytes costs a fraction of inflating it.
    private static readonly Lazy<StdlibEntry[]> s_entries = new(LoadEntries);
    private static readonly Lazy<string> s_extracted = new(Extract);

    private static Stream OpenZip() => PythonWasm2Cs.PythonStdlib.OpenZip();

    // The build's configuration, which sysconfig imports by this name: python.wasm's build makes
    // it and the library archive does not carry it, so sysconfig.get_config_var (and zoneinfo,
    // which asks it for TZPATH) failed on the import. The values a build for WASI has.
    private const string SysconfigDataName = "_sysconfigdata__wasi_wasm32-wasi.py";
    private const string SysconfigData = """
        # Supplied by cs-python: python.wasm's build configuration, which the library archive leaves out.
        build_time_vars = {
            'ABIFLAGS': '', 'CC': 'clang', 'CFLAGS': '', 'CONFIG_ARGS': '', 'EXE': '', 'EXT_SUFFIX': '.cpython-314-wasm32-wasi.so',
            'HOST_GNU_TYPE': 'wasm32-unknown-wasip1', 'LDFLAGS': '', 'LIBDIR': '/lib', 'MULTIARCH': 'wasm32-wasi',
            'PY_CFLAGS': '', 'PY_CFLAGS_NODIST': '', 'PY_CORE_CFLAGS': '', 'PY_LDFLAGS_NODIST': '', 'PY_STDMODULE_CFLAGS': '',
            'Py_DEBUG': 0, 'Py_ENABLE_SHARED': 0, 'Py_GIL_DISABLED': 0, 'SOABI': 'cpython-314-wasm32-wasi', 'TZPATH': '',
            'VERSION': '3.14', 'abs_builddir': '/', 'exec_prefix': '/', 'prefix': '/', 'srcdir': '/',
        }

        """;

    private static StdlibEntry[] LoadEntries()
    {
        using var zip = new ZipArchive(OpenZip(), ZipArchiveMode.Read);
        var entries = new List<StdlibEntry>(zip.Entries.Count);
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith('/'))
            {
                entries.Add(new StdlibEntry(e.FullName, true, [], default));
                continue;
            }
            using var s = e.Open();
            var data = new byte[e.Length];
            s.ReadExactly(data);
            entries.Add(new StdlibEntry(e.FullName, false, data, e.LastWriteTime));
        }
        if (!entries.Exists(e => e.Name == SysconfigDataName))
            entries.Add(new StdlibEntry(SysconfigDataName, false, System.Text.Encoding.UTF8.GetBytes(SysconfigData), entries.Find(e => !e.IsDirectory).Modified));
        return [.. entries];
    }

    /// <summary>An empty in-memory file system. Separate ones share nothing.</summary>
    public static MemoryFileSystem NewMemory() => new();

    /// <summary>
    /// An in-memory file system pre-loaded with the embedded standard library at its root, ready
    /// to back an instance; <see cref="PythonConfig.StdlibDir"/> stays <c>/</c>. It is what a null
    /// <see cref="PythonConfig.FileSystem"/> gets; make one to add files of your own
    /// (<see cref="MemoryFileSystem.AddFile"/>) before the instance starts. Each call returns an
    /// independent file system: what one instance writes, no other sees (a file's bytes are
    /// shared until it is first written to).
    /// </summary>
    public static MemoryFileSystem NewStdlibMemory()
    {
        var fs = new MemoryFileSystem();
        foreach (var e in s_entries.Value)
        {
            if (e.IsDirectory) fs.AddDirectory(e.Name);
            else fs.AddSharedFile(e.Name, e.Data, e.Modified);
        }
        if (Volatile.Read(ref s_bytecode) is { } bytecode)
            foreach (var (name, data) in bytecode) fs.AddSharedFile(name, data);
        return fs;
    }

    // The modules CPython imports from source as it starts (encodings) and at the first Eval (ast)
    // are compiled by every instance: a third of the start. The first instance on the default
    // file system leaves their bytecode in __pycache__, taken from there before any code of the
    // application has run in it, and every later file system starts with it. The bytecode is valid for a source file of
    // the time and size it records, which is why the library's files have their archive's times
    // in every file system; a file put in a library file's place has another time, and is compiled.
    private static (string Name, byte[] Data)[]? s_bytecode;
    private static int s_bytecodeTries = 4;
    private static readonly Lock s_bytecodeLock = new();

    /// <summary>The number of bytecode files later file systems start with; 0 before the first instance has started.</summary>
    internal static int SharedBytecodeFiles => Volatile.Read(ref s_bytecode)?.Length ?? 0;

    /// <summary>Whether <see cref="TakeStartupBytecode"/> still has something to do.</summary>
    internal static bool WantsStartupBytecode => Volatile.Read(ref s_bytecodeTries) > 0;

    /// <summary>
    /// Takes the bytecode the interpreter wrote as it started on <paramref name="fs"/>, a file
    /// system of <see cref="NewStdlibMemory"/> nothing else has written to. Once per process; an
    /// instance that wrote none (its environment said not to) leaves it to the next few.
    /// </summary>
    internal static void TakeStartupBytecode(MemoryFileSystem fs)
    {
        if (Volatile.Read(ref s_bytecodeTries) <= 0) return;
        lock (s_bytecodeLock)
        {
            if (s_bytecodeTries <= 0) return;
            var found = FindBytecode(fs);
            if (found.Length == 0)
            {
                s_bytecodeTries--;
                return;
            }
            Volatile.Write(ref s_bytecode, found);
            Volatile.Write(ref s_bytecodeTries, 0);
        }
    }

    private static (string Name, byte[] Data)[] FindBytecode(MemoryFileSystem fs)
    {
        var found = new List<(string, byte[])>();
        // The archive names files only: the directories are those of the files' names.
        var dirs = new SortedSet<string>(StringComparer.Ordinal) { "" };
        foreach (var e in s_entries.Value)
        {
            int slash = e.Name.TrimEnd('/').LastIndexOf('/');
            if (e.IsDirectory) dirs.Add(e.Name.TrimEnd('/') + "/");
            else if (slash > 0) dirs.Add(e.Name[..(slash + 1)]);
        }
        foreach (string dir in dirs)
        {
            string cache = dir + "__pycache__";
            if (fs.ReadDirectory(cache, out var names) != WasiErrno.Success) continue;
            foreach (var n in names)
            {
                if (n.Type != WasiFileType.RegularFile || !n.Name.EndsWith(".pyc", StringComparison.Ordinal)) continue;
                if (fs.ReadFile(cache + "/" + n.Name) is { } data) found.Add((cache + "/" + n.Name, data));
            }
        }
        return [.. found];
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
    /// Where the command mounts the standard library (<see cref="PythonConfig.StdlibFileSystem"/>)
    /// on the host's file system: a path no host is likely to have.
    /// </summary>
    public const string StdlibMount = "/cspython-stdlib";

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
        string sysconfig = Path.Combine(dir, SysconfigDataName);
        if (!File.Exists(sysconfig)) File.WriteAllText(sysconfig, SysconfigData);
        return dir;
    }
}
