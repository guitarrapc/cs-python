using System.Collections.Concurrent;
using Wasm2Cs.Wasi;

namespace CsPython;

/// <summary>
/// The host's file system on Windows, where there is no single root: the guest's root holds one
/// directory per drive, named by its letter in lower case, so <c>C:\Users\me</c> is
/// <c>/c/Users/me</c> to the guest. Each drive is a <see cref="HostFileSystem"/> on its root
/// directory, made when a path first names it. The root itself and the drive directories cannot
/// be created, removed or renamed, and nothing moves from one drive to another by a rename or
/// a hard link (EXDEV), as between file systems.
/// </summary>
internal sealed class DriveFileSystem : IWasiFileSystem, IDisposable
{
    private readonly Func<char, string?> _rootOf;
    private readonly Func<IEnumerable<char>> _drives;
    private readonly ConcurrentDictionary<char, IWasiFileSystem?> _open = new();

    /// <summary>The drives of this machine.</summary>
    public DriveFileSystem() : this(HostRootOf, HostDrives) { }

    /// <param name="rootOf">The host directory of a drive (a lower-case letter), or null when there is none.</param>
    /// <param name="drives">The letters to list in the root, in lower case.</param>
    internal DriveFileSystem(Func<char, string?> rootOf, Func<IEnumerable<char>> drives)
    {
        _rootOf = rootOf;
        _drives = drives;
    }

    private static string? HostRootOf(char letter)
    {
        string root = char.ToUpperInvariant(letter) + ":\\";
        return Directory.Exists(root) ? root : null;
    }

    private static IEnumerable<char> HostDrives()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            // A: to Z: only, and only those with a volume in them.
            if (drive.Name.Length == 3 && drive.Name[1] == ':' && char.IsAsciiLetter(drive.Name[0]) && drive.IsReady)
                yield return char.ToLowerInvariant(drive.Name[0]);
        }
    }

    public void Dispose()
    {
        foreach (var fs in _open.Values) (fs as IDisposable)?.Dispose();
        _open.Clear();
    }

    /// <summary>
    /// Splits <paramref name="path"/> into its drive and the path on it. False for the root (an
    /// empty path) and for a first component that is no drive, with the errno of each:
    /// <see cref="WasiErrno.Success"/> for the root.
    /// </summary>
    private bool Drive(string path, out IWasiFileSystem fs, out string rest, out WasiErrno error)
    {
        fs = null!;
        rest = "";
        error = WasiErrno.Success;
        if (path.Length == 0) return false;
        int slash = path.IndexOf('/');
        string name = slash < 0 ? path : path[..slash];
        error = WasiErrno.NoEnt;
        // The listing has lower-case letters; the drive of another spelling is the same drive, as
        // names on a Windows volume are.
        if (name.Length != 1 || !char.IsAsciiLetter(name[0])) return false;
        var found = _open.GetOrAdd(char.ToLowerInvariant(name[0]), letter => _rootOf(letter) is { } root ? new HostFileSystem(root) : null);
        if (found == null)
        {
            // A drive may appear later (a volume mounted, a disc put in): ask again next time.
            _open.TryRemove(new KeyValuePair<char, IWasiFileSystem?>(char.ToLowerInvariant(name[0]), null));
            return false;
        }
        fs = found;
        rest = slash < 0 ? "" : path[(slash + 1)..];
        error = WasiErrno.Success;
        return true;
    }

    /// <summary>The errno of a change to the root or to a drive directory itself, when that is what <paramref name="path"/> names.</summary>
    private bool Entry(string path, out IWasiFileSystem fs, out string rest, out WasiErrno error)
    {
        if (!Drive(path, out fs, out rest, out error))
        {
            // The root takes no entries but the drives: a new name in it is refused, not missing.
            if (path.Length == 0 || !path.Contains('/')) error = WasiErrno.Perm;
            return false;
        }
        if (rest.Length == 0)
        {
            error = WasiErrno.Perm;
            return false;
        }
        return true;
    }

    private static readonly WasiFileStat s_root = new(0, 1, WasiFileType.Directory, 1, 0, 0, 0, 0);

    public WasiErrno Stat(string path, out WasiFileStat stat)
    {
        if (Drive(path, out var fs, out string rest, out var error)) return fs.Stat(rest, out stat);
        stat = error == WasiErrno.Success ? s_root : default;
        return error;
    }

    public WasiErrno ReadLink(string path, out string target)
    {
        if (Drive(path, out var fs, out string rest, out var error) && rest.Length != 0) return fs.ReadLink(rest, out target);
        target = "";
        // The root and the drives are directories, not links.
        return error == WasiErrno.Success ? WasiErrno.Inval : error;
    }

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, out IWasiFile? file)
    {
        if (Drive(path, out var fs, out string rest, out var error) && rest.Length != 0) return fs.OpenFile(rest, flags, out file);
        file = null;
        return error == WasiErrno.Success ? WasiErrno.IsDir : error;
    }

    public WasiErrno ReadDirectory(string path, out IReadOnlyList<WasiDirEntry> entries)
    {
        if (Drive(path, out var fs, out string rest, out var error)) return fs.ReadDirectory(rest, out entries);
        var list = new List<WasiDirEntry>();
        if (error == WasiErrno.Success)
        {
            foreach (char letter in _drives()) list.Add(new WasiDirEntry(letter.ToString(), WasiFileType.Directory, (ulong)letter));
        }
        entries = list;
        return error;
    }

    public WasiErrno CreateDirectory(string path)
    {
        if (Entry(path, out var fs, out string rest, out var error)) return fs.CreateDirectory(rest);
        // An existing drive directory, as mkdir reports any existing directory.
        return Drive(path, out _, out _, out _) || path.Length == 0 ? WasiErrno.Exist : error;
    }

    public WasiErrno RemoveDirectory(string path) =>
        Entry(path, out var fs, out string rest, out var error) ? fs.RemoveDirectory(rest) : error;

    public WasiErrno Unlink(string path) =>
        Entry(path, out var fs, out string rest, out var error) ? fs.Unlink(rest) : error;

    public WasiErrno Rename(string from, string to)
    {
        if (!Entry(from, out var source, out string fromRest, out var error)) return error;
        if (!Entry(to, out var target, out string toRest, out error)) return error;
        return ReferenceEquals(source, target) ? source.Rename(fromRest, toRest) : WasiErrno.Xdev;
    }

    public WasiErrno Symlink(string target, string path) =>
        Entry(path, out var fs, out string rest, out var error) ? fs.Symlink(target, rest) : error;

    public WasiErrno Link(string existing, string path)
    {
        if (!Entry(existing, out var source, out string existingRest, out var error)) return error;
        if (!Entry(path, out var target, out string rest, out error)) return error;
        return ReferenceEquals(source, target) ? source.Link(existingRest, rest) : WasiErrno.Xdev;
    }

    public WasiErrno SetTimes(string path, ulong? accessTime, ulong? modifyTime) =>
        Entry(path, out var fs, out string rest, out var error) ? fs.SetTimes(rest, accessTime, modifyTime) : error;

    /// <summary>
    /// The guest's path of the Windows path <paramref name="fullPath"/>, which is full and starts
    /// with a drive (<c>C:\Users\me</c> gives <c>/c/Users/me</c>).
    /// </summary>
    /// <exception cref="ArgumentException">The path has no drive letter (a UNC path, a device path): the guest cannot reach it.</exception>
    internal static string GuestPath(string fullPath)
    {
        if (fullPath.Length < 3 || !char.IsAsciiLetter(fullPath[0]) || fullPath[1] != ':' || (fullPath[2] != '\\' && fullPath[2] != '/'))
            throw new ArgumentException($"python: \"{fullPath}\" is not on a drive with a letter, so the host file system cannot reach it", nameof(fullPath));
        string rest = fullPath[3..].Replace('\\', '/').TrimEnd('/');
        string drive = "/" + char.ToLowerInvariant(fullPath[0]);
        return rest.Length == 0 ? drive : drive + "/" + rest;
    }
}
