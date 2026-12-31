using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wasm2Cs.Wasi;

namespace CsPython;

/// <summary>A wheel found by <see cref="PythonPackages.ResolveAsync"/>: one version of one package, and its file.</summary>
/// <param name="Name">The package's normalized name (<c>charset-normalizer</c>).</param>
/// <param name="Version">The version chosen.</param>
/// <param name="FileName">The wheel's file name on the index.</param>
/// <param name="Data">The wheel: a zip archive.</param>
public sealed record PythonWheel(string Name, string Version, string FileName, byte[] Data);

/// <summary>
/// Third-party packages for an instance: what <c>pip install</c> does for a pure-Python package,
/// done by the host. The interpreter cannot run pip (it has no zlib, no TLS and no threads), and
/// it cannot load a C extension (its modules are those compiled into it), so only wheels tagged
/// <c>none-any</c> install; a package that needs compiled code (numpy, pydantic-core) is refused
/// with a message that says so.
/// </summary>
public static class PythonPackages
{
    /// <summary>The index <see cref="ResolveAsync"/> asks: PyPI's JSON API.</summary>
    public const string DefaultIndex = "https://pypi.org/pypi";

    /// <summary>The directory, in an in-memory file system, that <see cref="Python.InstallWheel(Stream, string?)"/> installs to by default.</summary>
    public const string DefaultSitePackages = "/site-packages";

    /// <summary>The largest wheel <see cref="ResolveAsync"/> downloads and the install methods read: 128 MiB.</summary>
    public const long MaxWheelBytes = 128L << 20;

    /// <summary>The most a wheel may unpack to, all its files together: 512 MiB. A wheel that holds more is refused, and so is one of more than 100,000 files.</summary>
    public const long MaxUnpackedBytes = 512L << 20;

    private const int MaxWheelFiles = 100_000;
    private const long MaxIndexBytes = 64L << 20;

    // The environment markers of the interpreter (PEP 508).
    private static readonly Dictionary<string, string> s_environment = new(StringComparer.Ordinal)
    {
        ["python_version"] = "3.14", ["python_full_version"] = "3.14.6", ["implementation_version"] = "3.14.6",
        ["implementation_name"] = "cpython", ["platform_python_implementation"] = "CPython",
        ["os_name"] = "posix", ["sys_platform"] = "wasi", ["platform_system"] = "", ["platform_machine"] = "wasm32",
        ["platform_release"] = "", ["platform_version"] = "",
    };
    private static readonly HashSet<string> s_versionMarkers = ["python_version", "python_full_version", "implementation_version"];

    // ------------------------------------------------------------------ installing

    /// <summary>
    /// Unpacks the wheel <paramref name="wheel"/> into the host directory <paramref name="directory"/>
    /// (a <c>site-packages</c> to put on <c>sys.path</c>).
    /// </summary>
    /// <exception cref="PythonHostException">The archive is not a wheel, or not a pure-Python one.</exception>
    public static void InstallWheel(Stream wheel, string directory)
    {
        ArgumentNullException.ThrowIfNull(wheel);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        string root = Path.GetFullPath(directory);
        Extract(wheel, (name, data) =>
        {
            string path = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
        });
    }

    /// <summary>Unpacks the wheel into <paramref name="directory"/> (a guest path) of <paramref name="fileSystem"/>.</summary>
    /// <exception cref="PythonHostException">The archive is not a wheel, or not a pure-Python one; or the file system refused a file.</exception>
    public static void InstallWheel(Stream wheel, IWasiFileSystem fileSystem, string directory = DefaultSitePackages)
    {
        ArgumentNullException.ThrowIfNull(wheel);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var made = new HashSet<string>(StringComparer.Ordinal);
        Extract(wheel, (name, data) =>
        {
            string path = directory.Trim('/') + "/" + name;
            if (fileSystem is MemoryFileSystem memory)
            {
                memory.AddFile(path, data);
                return;
            }
            string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string dir = "";
            for (int i = 0; i < parts.Length - 1; i++)
            {
                dir = dir.Length == 0 ? parts[i] : dir + "/" + parts[i];
                if (!made.Add(dir)) continue;
                var made1 = fileSystem.CreateDirectory(dir);
                if (made1 is not (WasiErrno.Success or WasiErrno.Exist)) throw new PythonHostException($"python: cannot create {dir}: {made1}");
            }
            var e = fileSystem.OpenFile(path, WasiOpenFlags.Write | WasiOpenFlags.Create | WasiOpenFlags.Truncate, out var file);
            if (e != WasiErrno.Success || file == null) throw new PythonHostException($"python: cannot write {path}: {e}");
            try
            {
                for (int at = 0; at < data.Length;)
                {
                    e = file.Write(data.AsSpan(at), (ulong)at, out int written);
                    if (e != WasiErrno.Success || written <= 0) throw new PythonHostException($"python: cannot write {path}: {e}");
                    at += written;
                }
            }
            finally
            {
                (file as IDisposable)?.Dispose();
            }
        });
    }

    /// <summary>The files a wheel installs, by their path under site-packages. Refuses a wheel that is not pure Python.</summary>
    private static void Extract(Stream wheel, Action<string, byte[]> write)
    {
        // What is unpacked is held in memory, so it is bounded: an archive can unpack to a
        // thousand times its size.
        if (wheel.CanSeek && wheel.Length - wheel.Position > MaxWheelBytes)
            throw new PythonHostException($"python: the wheel is larger than {MaxWheelBytes >> 20} MiB");
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(wheel, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException e)
        {
            throw new PythonHostException("python: not a wheel (not a zip archive): " + e.Message, e);
        }
        using (zip)
        {
            var info = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".dist-info/WHEEL", StringComparison.Ordinal) && e.FullName.Count(c => c == '/') == 1)
                ?? throw new PythonHostException("python: not a wheel (no .dist-info/WHEEL)");
            string dist = info.FullName[..info.FullName.IndexOf(".dist-info/", StringComparison.Ordinal)];
            string text;
            using (var r = new StreamReader(info.Open(), Encoding.UTF8)) text = r.ReadToEnd();
            var tags = new List<string>();
            foreach (string line in text.Split('\n'))
                if (line.StartsWith("Tag:", StringComparison.OrdinalIgnoreCase)) tags.Add(line[4..].Trim());
            // Every tag is for any platform (py2-none-any beside py3-none-any is still pure), and one is for this Python.
            if (tags.Count == 0 || tags.Any(t => !t.EndsWith("-none-any", StringComparison.Ordinal)) || !tags.Any(IsPureTag))
                throw NotPure(dist, tags.Count == 0 ? "no tag" : string.Join(", ", tags));

            if (zip.Entries.Count > MaxWheelFiles) throw new PythonHostException($"python: the wheel {dist} holds more than {MaxWheelFiles} files");
            // Refused before a file is written when the sizes the archive declares say so; a
            // declared size is the archive's word, so what is read is counted as well.
            long declared = 0;
            foreach (var e in zip.Entries)
                if ((declared += e.Length) > MaxUnpackedBytes) throw TooLarge(dist);
            long unpacked = 0;
            byte[] buffer = new byte[81920];
            string data = dist + ".data/";
            foreach (var e in zip.Entries)
            {
                string name = e.FullName;
                if (name.EndsWith('/')) continue;
                if (name.StartsWith(data, StringComparison.Ordinal))
                {
                    // Only the library part of a .data directory belongs in site-packages; scripts and headers do not.
                    string rest = name[data.Length..];
                    if (rest.StartsWith("purelib/", StringComparison.Ordinal)) name = rest["purelib/".Length..];
                    else if (rest.StartsWith("platlib/", StringComparison.Ordinal)) throw NotPure(dist, "it has a platlib directory");
                    else continue;
                }
                if (name.Length == 0 || name.StartsWith('/') || name.Contains('\\') || name.Contains(':') || name.Split('/').Any(p => p is "" or "." or ".."))
                    throw new PythonHostException($"python: the wheel {dist} holds a file outside its directory: {e.FullName}");
                if (name.EndsWith(".so", StringComparison.Ordinal) || name.EndsWith(".pyd", StringComparison.Ordinal) || name.EndsWith(".dylib", StringComparison.Ordinal))
                    throw NotPure(dist, "it holds " + name);
                using var s = e.Open();
                using var ms = new MemoryStream((int)Math.Min(e.Length, int.MaxValue / 2));
                for (int n; (n = s.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    if ((unpacked += n) > MaxUnpackedBytes) throw TooLarge(dist);
                    ms.Write(buffer, 0, n);
                }
                write(name, ms.ToArray());
            }
        }
    }

    private static PythonHostException TooLarge(string dist) =>
        new($"python: the wheel {dist} unpacks to more than {MaxUnpackedBytes >> 20} MiB");

    /// <summary>The body of a response, refused beyond <paramref name="limit"/> bytes whatever length it declares.</summary>
    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage resp, long limit, string url, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } declared && declared > limit)
            throw new PythonHostException($"python: {url} is larger than {limit >> 20} MiB");
        using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[81920];
        for (int n; (n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
        {
            if (ms.Length + n > limit) throw new PythonHostException($"python: {url} is larger than {limit >> 20} MiB");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    private static PythonHostException NotPure(string dist, string why) => new(
        $"python: the wheel {dist} is not pure Python ({why}). This interpreter loads no compiled extension module: "
        + "only wheels tagged none-any install.");

    /// <summary>Whether a wheel tag (<c>py3-none-any</c>) is one this interpreter runs.</summary>
    private static bool IsPureTag(string tag)
    {
        string[] p = tag.Split('-');
        return p.Length == 3 && p[1] == "none" && p[2] == "any" && p[0].Split('.').Any(x => x is "py3" or "py314" or "py30" || x.StartsWith("py3", StringComparison.Ordinal) && int.TryParse(x.AsSpan(3), out int minor) && minor <= 14);
    }

    // ------------------------------------------------------------------ resolving

    /// <summary>
    /// Finds and downloads the wheels of <paramref name="requirements"/> (<c>requests</c>,
    /// <c>attrs>=23</c>, <c>rich[jupyter]==13.*</c>) and of what they require, from PyPI: for each
    /// package the newest release that is not a pre-release, that every requirement on it allows,
    /// and that has a pure-Python wheel for this interpreter. Each file is checked against the
    /// SHA-256 the index gives.
    /// </summary>
    /// <remarks>
    /// The choice is made once per package, in the order the requirements are met: a later
    /// requirement that the chosen version does not satisfy is an error, not a reason to choose
    /// again (pip would backtrack). Pin a version to settle such a case.
    /// </remarks>
    /// <param name="requirements">The requirements, as pip takes them (PEP 508, without URLs).</param>
    /// <param name="http">The client to use; one of its own when null.</param>
    /// <param name="index">The JSON API to ask (<see cref="DefaultIndex"/>).</param>
    /// <param name="cancellationToken">Stops the downloads.</param>
    /// <exception cref="PythonHostException">A package or a suitable release was not found, a package has no pure-Python wheel, or two requirements conflict.</exception>
    public static async Task<IReadOnlyList<PythonWheel>> ResolveAsync(IEnumerable<string> requirements, HttpClient? http = null, string index = DefaultIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        bool own = http == null;
        http ??= new HttpClient();
        try
        {
            var chosen = new Dictionary<string, (PythonWheel Wheel, HashSet<string> Extras)>(StringComparer.Ordinal);
            var order = new List<string>();
            var queue = new Queue<(Requirement Req, string By)>();
            foreach (string r in requirements)
            {
                var req = Requirement.Parse(r);
                if (req.Marker == null || EvalMarker(req.Marker, [])) queue.Enqueue((req, "the request"));
            }
            while (queue.Count > 0)
            {
                var (req, by) = queue.Dequeue();
                if (chosen.TryGetValue(req.Name, out var had))
                {
                    if (!req.Allows(had.Wheel.Version))
                        throw new PythonHostException($"python: {by} requires {req.Text}, but {req.Name} {had.Wheel.Version} was already chosen. Pin a version of {req.Name} that suits both.");
                    var more = req.Extras.Where(x => !had.Extras.Contains(x)).ToArray();
                    if (more.Length == 0) continue;
                    // New extras of a package already chosen: their requirements only.
                    foreach (string x in more) had.Extras.Add(x);
                    foreach (var dep in await RequiresAsync(http, index, req.Name, had.Wheel.Version, cancellationToken).ConfigureAwait(false))
                        if (dep.Marker != null && more.Any(x => EvalMarker(dep.Marker, [x])) && !EvalMarker(dep.Marker, [])) queue.Enqueue((dep, $"{req.Name}[{string.Join(',', more)}]"));
                    continue;
                }
                var wheel = await ChooseAsync(http, index, req, by, cancellationToken).ConfigureAwait(false);
                chosen[req.Name] = (wheel, [.. req.Extras]);
                order.Add(req.Name);
                foreach (var dep in await RequiresAsync(http, index, req.Name, wheel.Version, cancellationToken).ConfigureAwait(false))
                    if (dep.Marker == null || EvalMarker(dep.Marker, req.Extras)) queue.Enqueue((dep, $"{req.Name} {wheel.Version}"));
            }
            return [.. order.Select(n => chosen[n].Wheel)];
        }
        finally
        {
            if (own) http.Dispose();
        }
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, string what, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) throw new PythonHostException($"python: {what} was not found on the index ({url})");
        if (!resp.IsSuccessStatusCode) throw new PythonHostException($"python: the index answered {(int)resp.StatusCode} for {url}");
        return JsonDocument.Parse(await ReadBoundedAsync(resp, MaxIndexBytes, url, ct).ConfigureAwait(false));
    }

    private static async Task<PythonWheel> ChooseAsync(HttpClient http, string index, Requirement req, string by, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(http, $"{index}/{req.Name}/json", "the package " + req.Name, ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Object)
            throw new PythonHostException($"python: the index lists no release of {req.Name}");
        var versions = new List<(PyVersion V, string Text, JsonElement Files)>();
        foreach (var rel in releases.EnumerateObject())
            if (PyVersion.TryParse(rel.Name, out var v) && !v.IsPreRelease && req.Allows(rel.Name)) versions.Add((v, rel.Name, rel.Value));
        versions.Sort((a, b) => b.V.CompareTo(a.V));
        bool anyFile = false;
        foreach (var (_, text, files) in versions)
        {
            foreach (var f in files.EnumerateArray())
            {
                if (f.TryGetProperty("yanked", out var y) && y.ValueKind == JsonValueKind.True) continue;
                anyFile = true;
                string file = f.GetProperty("filename").GetString() ?? "";
                if (f.GetProperty("packagetype").GetString() != "bdist_wheel" || !IsPureWheelName(file)) continue;
                if (f.TryGetProperty("requires_python", out var rp) && rp.ValueKind == JsonValueKind.String && rp.GetString() is { Length: > 0 } needs
                    && !Specifier.ParseAll(needs).All(s => s.Allows(s_environment["python_full_version"]))) continue;
                string url = f.GetProperty("url").GetString()!;
                byte[] data;
                using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) throw new PythonHostException($"python: the index answered {(int)resp.StatusCode} for {url}");
                    data = await ReadBoundedAsync(resp, MaxWheelBytes, url, ct).ConfigureAwait(false);
                }
                if (f.TryGetProperty("digests", out var d) && d.TryGetProperty("sha256", out var sha) && sha.GetString() is { Length: > 0 } want
                    && !string.Equals(Convert.ToHexString(SHA256.HashData(data)), want, StringComparison.OrdinalIgnoreCase))
                    throw new PythonHostException($"python: {file} does not have the SHA-256 the index gives for it");
                return new PythonWheel(req.Name, text, file, data);
            }
        }
        if (versions.Count == 0) throw new PythonHostException($"python: no release of {req.Name} satisfies {req.Text} (required by {by})");
        throw new PythonHostException(anyFile
            ? $"python: {req.Name} has no pure-Python wheel (required by {by}): it ships wheels built for a platform, or source to build. This interpreter loads no compiled extension module and builds nothing: only wheels tagged none-any install."
            : $"python: no release of {req.Name} that satisfies {req.Text} has files (required by {by})");
    }

    private static bool IsPureWheelName(string file)
    {
        if (!file.EndsWith(".whl", StringComparison.Ordinal)) return false;
        string[] p = file[..^4].Split('-');
        return p.Length >= 5 && IsPureTag(string.Join('-', p[^3..]));
    }

    private static async Task<List<Requirement>> RequiresAsync(HttpClient http, string index, string name, string version, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(http, $"{index}/{name}/{version}/json", $"{name} {version}", ct).ConfigureAwait(false);
        var list = new List<Requirement>();
        if (doc.RootElement.TryGetProperty("info", out var info) && info.TryGetProperty("requires_dist", out var rd) && rd.ValueKind == JsonValueKind.Array)
            foreach (var r in rd.EnumerateArray())
                if (r.GetString() is { Length: > 0 } text) list.Add(Requirement.Parse(text));
        return list;
    }

    /// <summary>The name pip compares packages by: lower case, runs of <c>-</c>, <c>_</c> and <c>.</c> as one <c>-</c>.</summary>
    internal static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        bool sep = false;
        foreach (char c in name.Trim())
        {
            if (c is '-' or '_' or '.') { sep = true; continue; }
            if (sep && sb.Length > 0) sb.Append('-');
            sep = false;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ requirements (PEP 508)

    internal sealed record Requirement(string Name, string[] Extras, Specifier[] Specifiers, string? Marker, string Text)
    {
        public bool Allows(string version) => Specifiers.All(s => s.Allows(version));

        public static Requirement Parse(string text)
        {
            string s = text.Trim();
            string? marker = null;
            int semi = s.IndexOf(';');
            if (semi >= 0)
            {
                marker = s[(semi + 1)..].Trim();
                s = s[..semi].Trim();
            }
            if (s.Contains('@')) throw new PythonHostException($"python: a requirement by URL is not supported: {text}");
            int i = 0;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '-' or '_' or '.')) i++;
            if (i == 0) throw new PythonHostException($"python: not a requirement: {text}");
            string name = Normalize(s[..i]);
            string rest = s[i..].Trim();
            string[] extras = [];
            if (rest.StartsWith('['))
            {
                int close = rest.IndexOf(']');
                if (close < 0) throw new PythonHostException($"python: not a requirement: {text}");
                extras = [.. rest[1..close].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize)];
                rest = rest[(close + 1)..].Trim();
            }
            if (rest.StartsWith('(') && rest.EndsWith(')')) rest = rest[1..^1];
            return new Requirement(name, extras, Specifier.ParseAll(rest), marker, s);
        }
    }

    /// <summary>One clause of a version specifier (<c>>=2.5</c>, <c>==1.*</c>, <c>~=3.1</c>).</summary>
    internal sealed record Specifier(string Op, string Version)
    {
        public static Specifier[] ParseAll(string text)
        {
            var list = new List<Specifier>();
            foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string op = new[] { "===", "==", "~=", "!=", ">=", "<=", ">", "<" }.FirstOrDefault(o => part.StartsWith(o, StringComparison.Ordinal))
                    ?? throw new PythonHostException($"python: not a version specifier: {part}");
                list.Add(new Specifier(op, part[op.Length..].Trim()));
            }
            return [.. list];
        }

        public bool Allows(string candidate)
        {
            if (Op == "===") return string.Equals(candidate, Version, StringComparison.OrdinalIgnoreCase);
            if (!PyVersion.TryParse(candidate, out var c)) return false;
            if (Version.EndsWith(".*", StringComparison.Ordinal) && Op is "==" or "!=")
            {
                if (!PyVersion.TryParse(Version[..^2], out var prefix)) return false;
                bool match = c.Epoch == prefix.Epoch && c.Release.Length >= 0 && PrefixMatch(c.Release, prefix.Release);
                return Op == "==" ? match : !match;
            }
            if (!PyVersion.TryParse(Version, out var v)) return false;
            int cmp = c.CompareTo(v);
            switch (Op)
            {
                case "==": return v.Local == null ? c.WithoutLocal().CompareTo(v) == 0 : cmp == 0;
                case "!=": return v.Local == null ? c.WithoutLocal().CompareTo(v) != 0 : cmp != 0;
                case ">=": return cmp >= 0;
                case "<=": return c.WithoutLocal().CompareTo(v) <= 0;
                case ">": return cmp > 0 && !(c.Post != null && v.Post == null && PrefixEqual(c, v));
                case "<": return cmp < 0 && !(c.IsPreRelease && !v.IsPreRelease && PrefixEqual(c, v));
                default:
                    {
                        // ~=X.Y.Z: >= X.Y.Z, == X.Y.*
                        if (v.Release.Length < 2) return false;
                        return cmp >= 0 && c.Epoch == v.Epoch && PrefixMatch(c.Release, v.Release[..^1]);
                    }
            }
        }

        private static bool PrefixEqual(PyVersion a, PyVersion b) => a.Epoch == b.Epoch && PyVersion.CompareRelease(a.Release, b.Release) == 0;

        private static bool PrefixMatch(int[] release, int[] prefix)
        {
            for (int i = 0; i < prefix.Length; i++)
                if ((i < release.Length ? release[i] : 0) != prefix[i]) return false;
            return true;
        }
    }

    /// <summary>A version (PEP 440): epoch, release numbers, pre-release, post-release, development release, local label.</summary>
    internal sealed record PyVersion(int Epoch, int[] Release, (int Kind, int N)? Pre, int? Post, int? Dev, string? Local) : IComparable<PyVersion>
    {
        public bool IsPreRelease => Pre != null || Dev != null;

        public PyVersion WithoutLocal() => Local == null ? this : this with { Local = null };

        public static bool TryParse(string text, out PyVersion version)
        {
            version = null!;
            string s = text.Trim().ToLowerInvariant();
            if (s.StartsWith('v')) s = s[1..];
            string? local = null;
            int plus = s.IndexOf('+');
            if (plus >= 0)
            {
                local = s[(plus + 1)..];
                s = s[..plus];
            }
            int epoch = 0, bang = s.IndexOf('!');
            if (bang >= 0)
            {
                if (!int.TryParse(s[..bang], NumberStyles.None, CultureInfo.InvariantCulture, out epoch)) return false;
                s = s[(bang + 1)..];
            }
            int i = 0;
            var release = new List<int>();
            while (true)
            {
                int start = i;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                if (i == start || !int.TryParse(s.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return false;
                release.Add(n);
                if (i < s.Length - 1 && s[i] == '.' && char.IsAsciiDigit(s[i + 1])) i++;
                else break;
            }
            (int, int)? pre = null;
            int? post = null, dev = null;
            while (i < s.Length)
            {
                if (s[i] is '.' or '-' or '_') i++;
                int start = i;
                while (i < s.Length && char.IsAsciiLetter(s[i])) i++;
                string word = s[start..i];
                if (i < s.Length && s[i] is '.' or '-' or '_') i++;
                start = i;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                int n = 0;
                if (i > start && !int.TryParse(s.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out n)) return false;
                switch (word)
                {
                    case "a" or "alpha": pre = (0, n); break;
                    case "b" or "beta": pre = (1, n); break;
                    case "rc" or "c" or "pre" or "preview": pre = (2, n); break;
                    case "post" or "rev" or "r": post = n; break;
                    case "dev": dev = n; break;
                    case "" when i > start: post = n; break; // 1.0-1
                    default: return false;
                }
            }
            version = new PyVersion(epoch, [.. release], pre, post, dev, local);
            return true;
        }

        internal static int CompareRelease(int[] a, int[] b)
        {
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                int x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
                if (x != y) return x.CompareTo(y);
            }
            return 0;
        }

        public int CompareTo(PyVersion? other)
        {
            if (other is null) return 1;
            int c = Epoch.CompareTo(other.Epoch);
            if (c != 0) return c;
            c = CompareRelease(Release, other.Release);
            if (c != 0) return c;
            // 1.0.dev1 < 1.0a1 < 1.0 < 1.0.post1
            c = PreKey(this).CompareTo(PreKey(other));
            if (c != 0) return c;
            c = (Post ?? -1).CompareTo(other.Post ?? -1);
            if (c != 0) return c;
            c = (Dev ?? int.MaxValue).CompareTo(other.Dev ?? int.MaxValue);
            if (c != 0) return c;
            return string.CompareOrdinal(Local ?? "", other.Local ?? "");

            static (int, int) PreKey(PyVersion v) => v.Pre is { } p ? (p.Kind, p.N) : v.Dev != null && v.Post == null ? (-1, 0) : (3, 0);
        }
    }

    // ------------------------------------------------------------------ environment markers

    /// <summary>Whether the marker holds for this interpreter, with <paramref name="extras"/> asked of the package (none: <c>extra == "x"</c> is false).</summary>
    internal static bool EvalMarker(string marker, IReadOnlyCollection<string> extras)
    {
        var tokens = MarkerTokens(marker);
        int at = 0;
        bool result = Or();
        if (at != tokens.Count) throw new PythonHostException($"python: not an environment marker: {marker}");
        return result;

        bool Or()
        {
            bool v = And();
            while (at < tokens.Count && tokens[at] == "or")
            {
                at++;
                bool r = And();
                v = v || r;
            }
            return v;
        }

        bool And()
        {
            bool v = Atom();
            while (at < tokens.Count && tokens[at] == "and")
            {
                at++;
                bool r = Atom();
                v = v && r;
            }
            return v;
        }

        bool Atom()
        {
            if (at < tokens.Count && tokens[at] == "(")
            {
                at++;
                bool v = Or();
                if (at >= tokens.Count || tokens[at++] != ")") throw new PythonHostException($"python: not an environment marker: {marker}");
                return v;
            }
            if (at + 1 >= tokens.Count) throw new PythonHostException($"python: not an environment marker: {marker}");
            string left = tokens[at++], op = tokens[at++];
            if (op == "not")
            {
                if (at >= tokens.Count || tokens[at++] != "in") throw new PythonHostException($"python: not an environment marker: {marker}");
                op = "not in";
            }
            if (at >= tokens.Count) throw new PythonHostException($"python: not an environment marker: {marker}");
            string right = tokens[at++];
            bool leftVar = left[0] != '"', rightVar = right[0] != '"';
            string variable = leftVar ? left : rightVar ? right : "";
            if (variable == "extra")
            {
                string want = Normalize(leftVar ? Value(right) : Value(left));
                bool has = extras.Contains(want);
                return op switch { "==" => has, "!=" => !has, _ => false };
            }
            string l = Value(left), r = Value(right);
            if (op == "in") return r.Contains(l, StringComparison.Ordinal);
            if (op == "not in") return !r.Contains(l, StringComparison.Ordinal);
            if (s_versionMarkers.Contains(variable))
            {
                // The variable's version against the literal's specifier, whichever side it is written on.
                if (leftVar) return new Specifier(op, r).Allows(l);
                string flipped = op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };
                return new Specifier(flipped, l).Allows(r);
            }
            int cmp = string.CompareOrdinal(l, r);
            return op switch { "==" or "===" => cmp == 0, "!=" => cmp != 0, "<" => cmp < 0, "<=" => cmp <= 0, ">" => cmp > 0, ">=" => cmp >= 0, "~=" => cmp == 0, _ => throw new PythonHostException($"python: not an environment marker: {marker}") };
        }

        string Value(string token)
        {
            if (token[0] == '"') return token[1..];
            return s_environment.TryGetValue(token, out string? v) ? v : throw new PythonHostException($"python: unknown environment marker variable {token} in: {marker}");
        }
    }

    /// <summary>The marker's tokens: words, operators, parentheses, and string literals as <c>"</c> followed by their text.</summary>
    private static List<string> MarkerTokens(string marker)
    {
        var tokens = new List<string>();
        for (int i = 0; i < marker.Length;)
        {
            char c = marker[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c is '(' or ')') { tokens.Add(c.ToString()); i++; continue; }
            if (c is '"' or '\'')
            {
                int end = marker.IndexOf(c, i + 1);
                if (end < 0) throw new PythonHostException($"python: not an environment marker: {marker}");
                tokens.Add("\"" + marker[(i + 1)..end]);
                i = end + 1;
                continue;
            }
            int start = i;
            if (char.IsLetter(c) || c == '_')
            {
                while (i < marker.Length && (char.IsLetterOrDigit(marker[i]) || marker[i] is '_' or '.')) i++;
                tokens.Add(marker[start..i].Replace('.', '_'));
                continue;
            }
            while (i < marker.Length && marker[i] is '=' or '!' or '<' or '>' or '~') i++;
            if (i == start) throw new PythonHostException($"python: not an environment marker: {marker}");
            tokens.Add(marker[start..i]);
        }
        return tokens;
    }
}
