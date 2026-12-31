using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace CsPython.Tests;

/// <summary><see cref="PythonPackages"/>: pure-Python wheels, installed and resolved by the host.</summary>
public sealed class PackagesTests : PythonTestBase
{
    private static byte[] Wheel(string dist, string tag, params (string Name, string Text)[] files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files.Append(($"{dist}.dist-info/WHEEL", $"Wheel-Version: 1.0\nRoot-Is-Purelib: true\n{string.Concat(tag.Split(' ').Select(t => $"Tag: {t}\n"))}")))
            {
                using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
                w.Write(text);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void APureWheelInstallsAndImports()
    {
        using var p = new Python();
        p.InstallWheel(new MemoryStream(Wheel("greet-1.0", "py2-none-any py3-none-any",
            ("greet/__init__.py", "from .words import HELLO\ndef hello(name):\n    return HELLO + ' ' + name\n"),
            ("greet/words.py", "HELLO = 'hello'\n"),
            ("greet-1.0.data/purelib/greet_extra.py", "X = 42\n"),
            ("greet-1.0.data/scripts/greet", "#!python\n"))));
        MustEval(p, "import greet, greet_extra, importlib.metadata");
        Assert.Equal("'hello wasm'", EvalRepr(p, "greet.hello('wasm')"));
        Assert.Equal("42", EvalRepr(p, "greet_extra.X"));
        Assert.Equal("'/site-packages/greet/__init__.py'", EvalRepr(p, "greet.__file__"));
        Assert.Equal("False", EvalRepr(p, "__import__('os').path.exists('/site-packages/greet-1.0.data')"));

        // A second wheel, after the first was imported.
        p.InstallWheel(new MemoryStream(Wheel("later-2.0", "py3-none-any", ("later.py", "Y = 7\n"))));
        MustEval(p, "import later");
        Assert.Equal("7", EvalRepr(p, "later.Y"));
    }

    [Fact]
    public void AWheelWithCompiledCodeIsRefused()
    {
        using var p = new Python();
        var e = Assert.Throws<PythonHostException>(() => p.InstallWheel(new MemoryStream(Wheel("fast-1.0", "cp314-cp314-manylinux_2_28_x86_64", ("fast/__init__.py", "")))));
        Assert.Contains("not pure Python", e.Message);
        e = Assert.Throws<PythonHostException>(() => p.InstallWheel(new MemoryStream(Wheel("sly-1.0", "py3-none-any", ("sly/_speedups.so", "")))));
        Assert.Contains("not pure Python", e.Message);
        e = Assert.Throws<PythonHostException>(() => p.InstallWheel(new MemoryStream(Wheel("out-1.0", "py3-none-any", ("../escape.py", "")))));
        Assert.Contains("outside its directory", e.Message);
        Assert.Throws<PythonHostException>(() => p.InstallWheel(new MemoryStream("not a zip"u8.ToArray())));
        Assert.Equal("False", EvalRepr(p, "__import__('os').path.exists('/escape.py')"));
    }

    [Fact]
    public void AWheelThatUnpacksTooLargeIsRefused()
    {
        // 600 MiB of zeros in a few hundred kilobytes of archive.
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("bomb-1.0.dist-info/WHEEL").Open())) w.Write("Wheel-Version: 1.0\nTag: py3-none-any\n");
            byte[] zeros = new byte[1 << 20];
            for (int f = 0; f < 3; f++)
            {
                using var s = zip.CreateEntry($"bomb/zeros{f}.py", CompressionLevel.Fastest).Open();
                for (int i = 0; i < 200; i++) s.Write(zeros);
            }
        }
        Assert.True(ms.Length < 8 << 20);
        using var p = new Python();
        long before = GC.GetTotalMemory(true);
        var e = Assert.Throws<PythonHostException>(() => p.InstallWheel(new MemoryStream(ms.ToArray())));
        Assert.Contains("unpacks to more than 512 MiB", e.Message);
        Assert.Equal("2", EvalRepr(p, "1 + 1"));
        Assert.True(GC.GetTotalMemory(true) - before < 256L << 20);
    }

    [Fact]
    public void ADownloadLargerThanTheLimitIsRefused()
    {
        var index = NewIndex();
        index.Add("huge", "1.0", "py3-none-any");
        index.Oversize = "huge-1.0-py3-none-any.whl";
        Assert.Contains("is larger than 128 MiB", Assert.Throws<PythonHostException>(() => Resolve(index, "huge")).Message);
    }

    [Fact]
    public void AWheelInstallsIntoAHostDirectory()
    {
        string dir = Directory.CreateTempSubdirectory("cs-python-site-").FullName;
        try
        {
            PythonPackages.InstallWheel(new MemoryStream(Wheel("greet-1.0", "py3-none-any", ("greet/__init__.py", "N = 3\n"))), dir);
            Assert.Equal("N = 3\n", File.ReadAllText(Path.Combine(dir, "greet", "__init__.py")));
            using var p = new Python(new PythonConfig { FileSystem = PythonFileSystem.Host(), StdlibDir = PythonFileSystem.GuestPath(PythonFileSystem.ExtractStdlib()) });
            // Not an in-memory file system: the directory has to be said.
            Assert.Throws<ArgumentException>(() => p.InstallWheel(new MemoryStream(Wheel("x-1", "py3-none-any", ("x.py", "")))));
            p.InstallWheel(new MemoryStream(Wheel("x-1", "py3-none-any", ("x.py", "Z = 9\n"))), PythonFileSystem.GuestPath(dir));
            MustEval(p, "import x, greet");
            Assert.Equal("(9, 3)", EvalRepr(p, "(x.Z, greet.N)"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("1.0", "1.0.0", 0)]
    [InlineData("1.0", "1.1", -1)]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1.0.dev1", "1.0a1", -1)]
    [InlineData("1.0a1", "1.0b1", -1)]
    [InlineData("1.0rc1", "1.0", -1)]
    [InlineData("1.0", "1.0.post1", -1)]
    [InlineData("1!0.5", "2.0", 1)]
    [InlineData("2026.11.20", "2026.6", 1)]
    public void VersionsCompare(string a, string b, int want)
    {
        Assert.True(PythonPackages.PyVersion.TryParse(a, out var x));
        Assert.True(PythonPackages.PyVersion.TryParse(b, out var y));
        Assert.Equal(want, Math.Sign(x.CompareTo(y)));
    }

    [Theory]
    [InlineData(">=2.5,<4", "3.22", true)]
    [InlineData(">=2.5,<4", "4.0", false)]
    [InlineData("==1.*", "1.9.3", true)]
    [InlineData("==1.*", "2.0", false)]
    [InlineData("!=1.5.7,>=1.5.6", "1.5.7", false)]
    [InlineData("~=3.1", "3.9", true)]
    [InlineData("~=3.1", "4.0", false)]
    [InlineData("~=3.1.2", "3.2", false)]
    [InlineData("<2", "2.0rc1", false)]
    [InlineData(">1.0", "1.0.post1", false)]
    [InlineData("==2.0", "2.0+local", true)]
    [InlineData("", "0.1", true)]
    public void SpecifiersAllow(string spec, string version, bool want) =>
        Assert.Equal(want, PythonPackages.Specifier.ParseAll(spec).All(s => s.Allows(version)));

    [Theory]
    [InlineData("python_version >= '3.8'", "", true)]
    [InlineData("python_version < \"3.10\"", "", false)]
    [InlineData("'3.11' <= python_full_version", "", true)]
    [InlineData("sys_platform == 'win32'", "", false)]
    [InlineData("sys_platform != 'win32' and (os_name == 'posix' or os_name == 'nt')", "", true)]
    [InlineData("extra == 'socks'", "", false)]
    [InlineData("extra == 'socks'", "socks", true)]
    [InlineData("python_version >= '3' and extra == \"Use_Chardet.on-py3\"", "use-chardet-on-py3", true)]
    [InlineData("platform_python_implementation not in 'PyPy'", "", true)]
    [InlineData("implementation_name == 'cpython'", "", true)]
    public void MarkersEvaluate(string marker, string extra, bool want) =>
        Assert.Equal(want, PythonPackages.EvalMarker(marker, extra.Length == 0 ? [] : [extra]));

    [Fact]
    public void RequirementsParse()
    {
        var r = PythonPackages.Requirement.Parse("Charset_Normalizer[Unicode.Backport] (<4,>=2) ; python_version >= '3'");
        Assert.Equal("charset-normalizer", r.Name);
        Assert.Equal(["unicode-backport"], r.Extras);
        Assert.Equal("python_version >= '3'", r.Marker);
        Assert.True(r.Allows("3.5.3"));
        Assert.False(r.Allows("4.0"));
        Assert.Throws<PythonHostException>(() => PythonPackages.Requirement.Parse("pkg @ https://example.invalid/pkg.whl"));
    }

    /// <summary>An index of a few packages, as PyPI's JSON API serves them.</summary>
    private sealed class Index : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = [];
        private readonly Dictionary<string, List<(string Version, string File, string Type, string[] Requires)>> _packages = [];
        public List<string> Asked { get; } = [];

        /// <summary>The file served as an endless body that declares no length.</summary>
        public string? Oversize { get; set; }

        private sealed class Endless : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) { Array.Clear(buffer, offset, count); return count; }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        public void Add(string name, string version, string tag, params string[] requires)
        {
            string file = tag == "sdist" ? $"{name}-{version}.tar.gz" : $"{name.Replace('-', '_')}-{version}-{tag}.whl";
            _files[file] = tag == "sdist" ? [1, 2, 3] : Wheel($"{name.Replace('-', '_')}-{version}", tag.Replace('.', ' ').Replace("py2 py3-none-any", "py2-none-any py3-none-any"), ($"{name.Replace('-', '_')}.py", $"V = '{version}'\n"));
            if (!_packages.TryGetValue(name, out var list)) _packages[name] = list = [];
            list.Add((version, file, tag == "sdist" ? "sdist" : "bdist_wheel", requires));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            Asked.Add(path);
            string[] p = path.Trim('/').Split('/');
            if (p[0] == "files" && p[1] == Oversize) return Ok(new StreamContent(new Endless()));
            if (p[0] == "files" && _files.TryGetValue(p[1], out var data)) return Ok(new ByteArrayContent(data));
            if (p[0] != "pypi" || !_packages.TryGetValue(p[1], out var versions)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var sb = new StringBuilder("{");
            if (p.Length == 4)
            {
                var v = versions.First(x => x.Version == p[2]);
                sb.Append("\"info\":{\"requires_dist\":[").Append(string.Join(',', v.Requires.Select(r => "\"" + r.Replace("\"", "\\\"") + "\""))).Append("]}");
            }
            else
            {
                sb.Append("\"releases\":{");
                sb.Append(string.Join(',', versions.GroupBy(x => x.Version).Select(g => $"\"{g.Key}\":[" + string.Join(',', g.Select(x =>
                    $"{{\"filename\":\"{x.File}\",\"packagetype\":\"{x.Type}\",\"yanked\":false,\"requires_python\":\">=3.8\",\"url\":\"https://index.test/files/{x.File}\",\"digests\":{{\"sha256\":\"{Convert.ToHexString(SHA256.HashData(_files[x.File])).ToLowerInvariant()}\"}}}}")) + "]")));
                sb.Append('}');
            }
            return Ok(new StringContent(sb.Append('}').ToString()));

            static Task<HttpResponseMessage> Ok(HttpContent c) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = c });
        }
    }

    private static Index NewIndex()
    {
        var index = new Index();
        index.Add("app", "1.0", "py3-none-any", "lib>=1,<2; python_version >= '3'", "extra-dep; extra == 'more'", "winonly; sys_platform == 'win32'");
        index.Add("lib", "1.0", "py3-none-any");
        index.Add("lib", "1.5", "py2.py3-none-any", "leaf");
        index.Add("lib", "1.9rc1", "py3-none-any");
        index.Add("lib", "2.0", "py3-none-any");
        index.Add("leaf", "0.3", "py3-none-any");
        index.Add("leaf", "0.4", "cp314-cp314-manylinux_2_28_x86_64");
        index.Add("extra-dep", "5.0", "py3-none-any");
        index.Add("native", "1.0", "cp314-cp314-win_amd64");
        index.Add("native", "1.0", "sdist");
        index.Add("wants-new-lib", "1.0", "py3-none-any", "lib>=2");
        return index;
    }

    private static IReadOnlyList<PythonWheel> Resolve(Index index, params string[] requirements)
    {
        using var http = new HttpClient(index);
        return PythonPackages.ResolveAsync(requirements, http, "https://index.test/pypi").GetAwaiter().GetResult();
    }

    [Fact]
    public void RequirementsResolveToPureWheels()
    {
        var index = NewIndex();
        var wheels = Resolve(index, "app");
        // The newest lib below 2 that is no pre-release; leaf 0.4 has no pure wheel, 0.3 has.
        Assert.Equal(["app-1.0", "lib-1.5", "leaf-0.3"], wheels.Select(w => w.Name + "-" + w.Version));
        Assert.DoesNotContain(index.Asked, a => a.Contains("winonly") || a.Contains("extra-dep"));

        Assert.Equal(["app-1.0", "lib-1.5", "extra-dep-5.0", "leaf-0.3"], Resolve(NewIndex(), "App[More]").Select(w => w.Name + "-" + w.Version));
        Assert.Equal(["lib-1.0"], Resolve(NewIndex(), "lib==1.0").Select(w => w.Name + "-" + w.Version));

        using var p = new Python();
        p.InstallWheels(wheels);
        MustEval(p, "import app, lib, leaf");
        Assert.Equal("('1.0', '1.5', '0.3')", EvalRepr(p, "(app.V, lib.V, leaf.V)"));
    }

    [Fact]
    public void WhatCannotInstallSaysWhy()
    {
        Assert.Contains("no pure-Python wheel", Assert.Throws<PythonHostException>(() => Resolve(NewIndex(), "native")).Message);
        Assert.Contains("not found", Assert.Throws<PythonHostException>(() => Resolve(NewIndex(), "nothing-there")).Message);
        Assert.Contains("no release of lib satisfies", Assert.Throws<PythonHostException>(() => Resolve(NewIndex(), "lib>=3")).Message);
        // No backtracking: the first choice of lib stands, and the later requirement says so.
        Assert.Contains("already chosen", Assert.Throws<PythonHostException>(() => Resolve(NewIndex(), "app", "wants-new-lib")).Message);
    }

    [Fact]
    public void PipWithoutInstallIsAUsageError()
    {
        var err = new MemoryStream();
        Assert.Equal(2, PythonCli.Run(["python", "-m", "pip", "list"], Stream.Null, new MemoryStream(), err));
        Assert.Contains("Only install is implemented", Encoding.UTF8.GetString(err.ToArray()));
    }
}
