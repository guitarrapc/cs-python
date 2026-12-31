using System.Net;
using System.Net.Sockets;
using System.Text;
using Wasm2Cs.Wasi;
using Xunit;

namespace CsPython.Tests;

/// <summary>
/// The behaviour of an instance through the public API: evaluation and the standard library, the
/// eval result contract (last-expression value, exceptions, SystemExit, captured stdio), the
/// per-instance stdio and memory cap, subprocesses, concurrent isolated instances, cancellation
/// of a runaway loop, the deny-all default, file system scoping and isolation, environment
/// isolation, and the outbound network policies.
/// </summary>
public class PythonTests : PythonTestBase
{
    [Fact]
    public void EvalBasics()
    {
        var p = NewPy();
        Assert.Equal(2, Int64Of(MustEval(p, "1 + 1").Value));
        MustEval(p, "import math, json");
        Assert.Equal("1.4142135623730951", EvalRepr(p, "math.sqrt(2)"));
        Assert.Equal("hi wasm2cs\n", MustEval(p, "print('hi wasm2cs')").Stdout);
        Assert.Equal("'{\"a\": 1}'", EvalRepr(p, "json.dumps({'a': 1})"));
    }

    [Fact]
    public void EvalLastExpressionValue()
    {
        var p = NewPy();
        var r = MustEval(p, "import json\nx = {'k': [1, 2]}\njson.dumps(x)");
        Assert.Equal("{\"k\": [1, 2]}", StrOf(r.Value));
        Assert.Equal(Kind.None, MustEval(p, "y = 5").Value.Kind);
        Assert.Equal(Kind.List, MustEval(p, "x['k']").Value.Kind);
        Assert.Equal(Kind.None, MustEval(p, "").Value.Kind);
        // A syntax error in a source of several statements is a real SyntaxError.
        var pe = Assert.IsType<PythonError>(p.Eval("x = 1\ndef (:\n").Error);
        Assert.Equal("SyntaxError", pe.Type);
    }

    [Fact]
    public void NormalAndStdlib()
    {
        var p = NewPy();
        Assert.Equal("5050", EvalRepr(p, "sum(range(101))"));
        // Globals persist across calls, as in a REPL.
        MustEval(p, "acc = 0");
        for (int n = 1; n <= 5; n++) MustEval(p, "acc += 1");
        Assert.Equal("5", EvalRepr(p, "acc"));

        MustEval(p, "import math, base64, hashlib, json, re, collections, textwrap, functools, datetime, decimal");
        (string Src, string Want)[] cases =
        [
            ("round(math.factorial(10))", "3628800"),
            // decimal and hashlib are backed by C code; a build that links them wrongly degrades
            // silently, so the arithmetic itself is pinned.
            ("str(decimal.Decimal('1.1') + decimal.Decimal('2.2'))", "'3.3'"),
            ("decimal.getcontext().prec", "28"),
            ("hashlib.md5(b'x').hexdigest()[:6]", "'9dd4e4'"),
            ("base64.b64encode(b'hi').decode()", "'aGk='"),
            ("hashlib.sha256(b'abc').hexdigest()[:8]", "'ba7816bf'"),
            ("json.dumps({'b':2,'a':1}, sort_keys=True)", "'{\"a\": 1, \"b\": 2}'"),
            ("re.findall(r'\\d+', 'a1b22c333')", "['1', '22', '333']"),
            ("collections.Counter('aabbbc')['b']", "3"),
            ("textwrap.shorten('a b c d e', width=7)", "'a [...]'"),
            ("functools.reduce(lambda a,b:a*b, range(1,6))", "120"),
            ("datetime.date(2020,2,29).isoformat()", "'2020-02-29'"),
        ];
        foreach (var (src, want) in cases) Assert.Equal(want, EvalRepr(p, src));
    }

    [Fact]
    public void EvalException()
    {
        var p = NewPy();
        var r = p.Eval("print('before')\nraise ValueError('boom')");
        var pe = Assert.IsType<PythonError>(r.Error);
        Assert.Equal("ValueError", pe.Type);
        Assert.Equal("boom", pe.PythonMessage);
        Assert.Equal("ValueError: boom", pe.Message);
        Assert.Contains("Traceback (most recent call last)", pe.Traceback);
        Assert.EndsWith("ValueError: boom", pe.Traceback.Trim());
        Assert.Equal("before\n", r.Stdout);
        // The instance is live: its args are reachable through the protocol.
        Assert.NotNull(pe.Value);
        var args = pe.Value.Attr("args").As<TupleValue>();
        Assert.Equal("boom", StrOf(args.Index(0)));

        // A user-defined exception reports its qualified name.
        r = p.Eval("class MyError(Exception):\n    pass\nraise MyError('x')");
        Assert.Equal("__main__.MyError", Assert.IsType<PythonError>(r.Error).Type);
    }

    [Fact]
    public void EvalSystemExit()
    {
        var p = NewPy();
        (string Src, int Code)[] cases =
        [
            ("import sys\nsys.exit()", 0),
            ("import sys\nsys.exit(3)", 3),
            ("raise SystemExit(7)", 7),
            ("raise SystemExit('bye')", 1),
        ];
        foreach (var (src, code) in cases)
        {
            var r = p.Eval(src);
            Assert.Equal(code, Python.ExitCode(r.Error));
            Assert.IsType<PythonExitException>(r.Error);
            if (src == "raise SystemExit('bye')") Assert.Contains("bye", r.Stderr);
        }
        Assert.Equal("2", EvalRepr(p, "1+1"));
        Assert.Null(Python.ExitCode(new Exception("other")));
        Assert.Null(Python.ExitCode(null));
    }

    [Fact]
    public void ConfigStdio()
    {
        // print() is captured by the bridge even though fd 1 discards by default.
        var p = NewPy();
        Assert.Contains("hello-bridge", MustEval(p, "print('hello-bridge')").Stdout);

        // Writes to the raw fd 1 go to the configured stream.
        var output = new MemoryStream();
        var p2 = NewPy(new PythonConfig { Stdout = output });
        MustEval(p2, "import os; os.write(1, b'raw-fd1')");
        Assert.Contains("raw-fd1", Encoding.UTF8.GetString(output.ToArray()));

        // The configured stdin backs sys.stdin.
        var p3 = NewPy(new PythonConfig { Stdin = new MemoryStream(Encoding.UTF8.GetBytes("line-in\nsecond\n")) });
        MustEval(p3, "import sys");
        string got = EvalRepr(p3, "sys.stdin.read()");
        Assert.Contains("line-in", got);
        Assert.Contains("second", got);
    }

    [Fact]
    public void ConfigMaxMemory()
    {
        var p = NewPy(new PythonConfig { MaxMemoryBytes = 64 << 20 });
        Assert.Equal("2", EvalRepr(p, "1 + 1"));
        var r = p.Eval("b = bytearray(200_000_000)");
        Assert.Equal("MemoryError", Assert.IsType<PythonError>(r.Error).Type);
        // The instance keeps working under the cap.
        Assert.Equal("3", EvalRepr(p, "1 + 2"));
    }

    private static bool AllowExec(string path, IReadOnlyList<string> argv) => true;

    [UnixFact]
    public void SubprocessRun()
    {
        var p = NewPy(new PythonConfig { Exec = AllowExec });
        MustEval(p, "import subprocess\nrc = subprocess.run(['/bin/echo', 'hi']).returncode");
        Assert.Equal("0", EvalRepr(p, "rc"));
    }

    [UnixFact]
    public void AbsoluteLinksAndNonBlockingPipes()
    {
        // What CPython's os, pathlib and io tests rely on (wasm2cs v0.23.3 and v0.23.4).
        var host = PythonCli.HostConfig();
        var p = NewPy(new PythonConfig { FileSystem = host.FileSystem, StdlibDir = host.StdlibDir, StdlibFileSystem = host.StdlibFileSystem });
        string dir = Directory.CreateTempSubdirectory("cs-python-links-").FullName;
        try
        {
            MustEval(p, $"import os\nd = {PyString(PythonFileSystem.GuestPath(dir))}\nopen(d + '/f', 'w').write('data')\nos.symlink(d + '/f', d + '/abs')");
            Assert.Equal("'data'", EvalRepr(p, "open(d + '/abs').read()"));
            Assert.Equal("True", EvalRepr(p, "os.path.realpath(d + '/abs') == os.path.realpath(d + '/f')"));
            // A name that ends in a slash is a directory's: no file is made of it.
            Assert.Equal("IsADirectoryError", Assert.IsType<PythonError>(p.Eval("open(d + '/new/', 'w')").Error).Type);
            Assert.False(File.Exists(Path.Combine(dir, "new")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        MustEval(p, "r, w = os.pipe()\nos.set_blocking(r, False)");
        Assert.Equal("BlockingIOError", Assert.IsType<PythonError>(p.Eval("os.read(r, 5)").Error).Type);
        Assert.Equal("b'spam'", EvalRepr(p, "os.write(w, b'spam') and os.read(r, 5)"));
    }

    [UnixFact]
    public void SubprocessFindsABareNameOnPath()
    {
        // The interpreter cannot fork, and posix_spawn takes a path: a bare name is looked up on
        // PATH in the guest's file system, as execvp does for a python process.
        var host = PythonCli.HostConfig();
        var p = NewPy(new PythonConfig
        {
            FileSystem = host.FileSystem,
            StdlibDir = host.StdlibDir, StdlibFileSystem = host.StdlibFileSystem,
            Exec = AllowExec,
            Env = ["PATH=/usr/bin:/bin"],
        });
        Assert.Equal("b'hi\\n'", EvalRepr(p, "__import__('subprocess').check_output(['echo', 'hi'])"));
        Assert.Equal("b'env\\n'", EvalRepr(p, "__import__('subprocess').check_output(['echo', 'env'], env={'PATH': '/bin:/usr/bin'})"));
        Assert.Equal("'subprocess'", EvalRepr(p, "__import__('subprocess').__spec__.name"));
        Assert.Equal("False", EvalRepr(p, "'<locals>' in type(__import__('subprocess').__spec__.loader).__qualname__ or '_cs_python_setup' in globals()"));
        // A name that is nowhere on PATH fails as it does in a python process.
        Assert.Equal("FileNotFoundError", Assert.IsType<PythonError>(p.Eval("__import__('subprocess').run(['no-such-program-here'])").Error).Type);
    }

    [UnixFact]
    public void SubprocessExitCode()
    {
        var p = NewPy(new PythonConfig { Exec = AllowExec });
        MustEval(p, "import subprocess\nrc = subprocess.run(['/bin/sh', '-c', 'exit 7']).returncode");
        Assert.Equal("7", EvalRepr(p, "rc"));
    }

    [UnixFact]
    public void SubprocessExecHook()
    {
        string? seen = null;
        IReadOnlyList<string>? seenArgv = null;
        var p = NewPy(new PythonConfig
        {
            Exec = (path, argv) =>
            {
                seen = path;
                seenArgv = argv;
                return false;
            },
        });
        string outText = PyTry(p, "import subprocess\nsubprocess.run(['/bin/echo', 'x'])");
        Assert.Equal("/bin/echo", seen);
        Assert.Equal(["/bin/echo", "x"], seenArgv);
        Assert.Contains("PermissionError", outText);
    }

    [UnixFact]
    public void SubprocessCaptureOutput()
    {
        var p = NewPy(new PythonConfig { Exec = AllowExec });
        MustEval(p, "import subprocess\nr = subprocess.run(['/bin/echo', 'cap-works'], capture_output=True)\nout = (r.returncode, r.stdout)");
        string got = EvalRepr(p, "out");
        Assert.Contains("cap-works", got);
        Assert.StartsWith("(0,", got);
    }

    [Fact]
    public void ConcurrentIsolation()
    {
        const int N = 4;
        var insts = new Python[N];
        for (int k = 0; k < N; k++) insts[k] = NewPy();

        Parallel.For(0, N, new ParallelOptions { MaxDegreeOfParallelism = N }, k => MustEval(insts[k], $"marker = {(k + 1) * 100}"));

        var threads = new Thread[N];
        var errors = new Exception?[N];
        for (int k = 0; k < N; k++)
        {
            int kk = k;
            threads[k] = new Thread(() =>
            {
                try
                {
                    MustEval(insts[kk], "s = 0\nfor _ in range(2000):\n    s += 1\n");
                    Assert.Equal((kk + 1) * 100, Int64Of(MustEval(insts[kk], "marker").Value));
                }
                catch (Exception e)
                {
                    errors[kk] = e;
                }
            });
            threads[k].Start();
        }
        foreach (var t in threads) t.Join();
        Assert.All(errors, Assert.Null);
    }

    [Fact]
    public void EvalCancellation()
    {
        var p = NewPy();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var e = Assert.ThrowsAny<OperationCanceledException>(() => p.Eval("while True:\n    pass\n", cts.Token));
        Assert.Equal(cts.Token, e.CancellationToken);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"interruption took {sw.Elapsed}");

        // The interpreter stays usable, and a token that does not fire leaves no interrupt behind.
        using var cts2 = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        Assert.Null(p.Eval("1+1", cts2.Token).Error);
        Assert.Equal("45", EvalRepr(p, "sum(range(10))"));

        // A token that is already canceled fails before any code runs.
        using var cts3 = new CancellationTokenSource();
        cts3.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => p.Eval("ran = True", cts3.Token));
        Assert.Equal("False", EvalRepr(p, "'ran' in globals()"));
    }

    [Fact]
    public void ZeroConfigDeniesCapabilities()
    {
        var p = NewPy();
        Assert.Contains("PermissionError", PyTry(p, "import subprocess\nsubprocess.run(['/bin/echo', 'x'])"));
        Assert.StartsWith("gaierror", PyTry(p, "import socket\nsocket.getaddrinfo('example.com', 80)"));
        Assert.Contains("Error", PyTry(p, "import socket\ns = socket.socket(socket.AF_INET, socket.SOCK_STREAM)\ns.connect(('93.184.216.34', 80))"));
        Assert.Contains("FileNotFoundError", PyTry(p, "open('/etc/hosts').read()"));
    }

    [Fact]
    public void HostDirectoryScopesGuestRoot()
    {
        // The extracted standard library directory doubles as the guest root, so the
        // interpreter starts from it with StdlibDir "/".
        string root = PythonFileSystem.ExtractStdlib();
        Assert.Equal(root, PythonFileSystem.ExtractStdlib());
        File.WriteAllText(Path.Combine(root, "ok.txt"), "visible");
        string outsideDir = Directory.CreateTempSubdirectory("cs-python-test-").FullName;
        string outside = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outside, "classified");
        try
        {
            var p = NewPy(new PythonConfig { FileSystem = PythonFileSystem.HostDirectory(root), StdlibDir = "/" });
            Assert.Equal("'visible'", EvalRepr(p, "open('/ok.txt').read()"));
            // The host's file, by the path the guest would use on the whole host file system and,
            // on Windows, by the host's own spelling too, which the sandbox refuses as a name.
            Assert.Contains("FileNotFoundError", PyTry(p, $"open({PyString(PythonFileSystem.GuestPath(outside))}).read()"));
            string direct = PyTry(p, $"open({PyString(outside)}).read()");
            Assert.True(direct.Contains("FileNotFoundError") || direct.Contains("PermissionError"), direct);
            Assert.DoesNotContain("classified", direct);
            MustEval(p, "open('/new.txt', 'w').write('hello')");
            Assert.Equal("hello", File.ReadAllText(Path.Combine(root, "new.txt")));
        }
        finally
        {
            Directory.Delete(outsideDir, true);
        }
    }

    private static string PyString(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    [Fact]
    public void HostFileSystemSeesHostPaths()
    {
        string dir = Directory.CreateTempSubdirectory("cs-python-test-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "data.txt"), "from-host");
            var p = NewPy(new PythonConfig { FileSystem = PythonFileSystem.Host(), StdlibDir = PythonFileSystem.GuestPath(PythonFileSystem.ExtractStdlib()) });
            Assert.Equal("'from-host'", EvalRepr(p, $"open({PyString(PythonFileSystem.GuestPath(Path.Combine(dir, "data.txt")))}).read()"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void EnvIsolation()
    {
        const string sentinel = "CSPYTHON_SENTINEL_DO_NOT_LEAK";
        Environment.SetEnvironmentVariable(sentinel, "1");
        var p = NewPy(new PythonConfig { Env = ["APP_MODE=sandbox"] });
        MustEval(p, "import os");
        Assert.Equal("'sandbox'", EvalRepr(p, "os.environ.get('APP_MODE')"));
        Assert.Equal("True", EvalRepr(p, $"os.environ.get('{sentinel}') is None"));
    }

    /// <summary>A loopback HTTP server that answers one request per connection, so the network tests need no outside host.</summary>
    private sealed class LoopbackHttp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public LoopbackHttp()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var c = await _listener.AcceptTcpClientAsync();
                        var s = c.GetStream();
                        var buf = new byte[1024];
                        _ = await s.ReadAsync(buf);
                        await s.WriteAsync("HTTP/1.0 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
                    }
                }
                catch (Exception)
                {
                    // The listener was stopped.
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Dispose() => _listener.Stop();
    }

    // Resolves localhost, connects, sends a minimal HTTP/1.0 GET and prints the status line:
    // getaddrinfo, connect, send and recv through the host's sockets.
    private static string HttpProbe(int port) => $"""
        import socket
        addr = socket.getaddrinfo("localhost", {port}, socket.AF_INET, socket.SOCK_STREAM)[0][4]
        s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        s.connect(addr)
        s.sendall(b"GET / HTTP/1.0\r\nHost: localhost\r\nConnection: close\r\n\r\n")
        resp = s.recv(64)
        s.close()
        print(resp.split(b"\r\n", 1)[0].decode())
        """;

    [Fact]
    public void OutboundConnect()
    {
        using var server = new LoopbackHttp();
        var p = NewPy(new PythonConfig { Dial = (_, _, _, _) => true, Resolve = _ => true });
        var r = MustEval(p, HttpProbe(server.Port));
        Assert.StartsWith("HTTP/", r.Stdout.Trim());
    }

    [Fact]
    public void OutboundDialPolicy()
    {
        using var server = new LoopbackHttp();
        var seen = new List<string>();
        var deny = NewPy(new PythonConfig
        {
            Resolve = _ => true,
            Dial = (network, host, ip, port) =>
            {
                seen.Add($"{network} {host}/{ip}:{port}");
                return false;
            },
        });
        string outText = PyTry(deny, $"import socket\naddr = socket.getaddrinfo('localhost', {server.Port}, socket.AF_INET, socket.SOCK_STREAM)[0][4]\ns = socket.socket(socket.AF_INET, socket.SOCK_STREAM)\ns.connect(addr)");
        Assert.Contains("Error", outText);
        Assert.Equal([$"tcp localhost/127.0.0.1:{server.Port}"], seen);

        // A literal address reaches the policy with no host name, and needs no Resolve.
        seen.Clear();
        var literal = NewPy(new PythonConfig
        {
            Dial = (network, host, ip, port) =>
            {
                seen.Add($"{network} {host}/{ip}:{port}");
                return true;
            },
        });
        MustEval(literal, $"import socket\ns = socket.socket(socket.AF_INET, socket.SOCK_STREAM)\ns.connect(('127.0.0.1', {server.Port}))\ns.close()");
        Assert.Equal([$"tcp /127.0.0.1:{server.Port}"], seen);

        var allow = NewPy(new PythonConfig { Dial = (_, _, _, _) => true, Resolve = _ => true });
        Assert.StartsWith("HTTP/", MustEval(allow, HttpProbe(server.Port)).Stdout.Trim());
    }

    [Fact]
    public void OutboundResolvePolicy()
    {
        using var server = new LoopbackHttp();
        var p = NewPy(new PythonConfig { Dial = (_, _, _, _) => true, Resolve = host => host == "localhost" });
        Assert.StartsWith("gaierror", PyTry(p, "import socket; socket.getaddrinfo('blocked.invalid', 80)"));
        Assert.StartsWith("HTTP/", MustEval(p, HttpProbe(server.Port)).Stdout.Trim());
    }

    [Fact]
    public void PerInstanceFileSystemIsolation()
    {
        var a = NewPy();
        var b = NewPy();
        MustEval(a, "open('/note.txt','w').write('from-A')");
        Assert.Equal("'from-A'", EvalRepr(a, "open('/note.txt').read()"));
        Assert.Contains("FileNotFoundError", PyTry(b, "open('/note.txt').read()"));
        MustEval(b, "open('/note.txt','w').write('from-B')");
        Assert.Equal("'from-B'", EvalRepr(b, "open('/note.txt').read()"));
        Assert.Equal("'from-A'", EvalRepr(a, "open('/note.txt').read()"));
        MustEval(a, "import os");
        MustEval(b, "import os");
        MustEval(a, "os.mkdir('/only_in_a')");
        Assert.Equal("True", EvalRepr(a, "os.path.isdir('/only_in_a')"));
        Assert.Equal("False", EvalRepr(b, "os.path.isdir('/only_in_a')"));
    }

    [Fact]
    public void RunFileAndAddPath()
    {
        MemoryFileSystem fs = PythonFileSystem.NewStdlibMemory();
        fs.AddDirectory("app/lib");
        fs.AddFile("app/helper.py", "def twice(x):\n    return 2 * x\n"u8);
        fs.AddFile("app/lib/extra.py", "VALUE = 'extra'\n"u8);
        fs.AddFile("app/main.py", """
            import sys
            import helper
            import extra
            print("name", __name__)
            print("argv", sys.argv)
            print("twice", helper.twice(21), extra.VALUE)
            if __name__ == "__main__":
                sys.exit(int(sys.argv[1]))
            """u8);

        var output = new MemoryStream();
        var p = NewPy(new PythonConfig { FileSystem = fs, Stdout = output });
        p.AddPath("/app/lib");
        var exit = Assert.Throws<PythonExitException>(() => p.RunFile("/app/main.py", ["5"]));
        Assert.Equal(5, exit.ExitCode);
        Assert.Equal(5, Python.ExitCode(exit));
        string got = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("name __main__", got);
        Assert.Contains("argv ['/app/main.py', '5']", got);
        Assert.Contains("twice 42 extra", got);

        // An uncaught exception in the script is a PythonError that names the file.
        fs.AddFile("app/boom.py", "x = 1\nraise RuntimeError('oops')\n"u8);
        var pe = Assert.Throws<PythonError>(() => p.RunFile("/app/boom.py"));
        Assert.Equal("RuntimeError", pe.Type);
        Assert.Contains("/app/boom.py", pe.Traceback);

        // A script that ends normally returns.
        fs.AddFile("app/fine.py", "print('fine')\n"u8);
        output.SetLength(0);
        p.RunFile("/app/fine.py");
        Assert.Contains("fine", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void UseAfterDispose()
    {
        var p = new Python();
        var lst = MustEval(p, "[1, 2, 3]").Value.As<ListValue>();
        Assert.False(p.IsDisposed);
        p.Dispose();
        p.Dispose();
        Assert.True(p.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => p.Eval("1"));
        Assert.Throws<ObjectDisposedException>(() => lst.Len());
        Assert.Throws<ObjectDisposedException>(() => p.Import("json"));
        Assert.Throws<ObjectDisposedException>(() => p.NewFunction("f", (_, _) => null));
    }

    [Fact]
    public void DisposeFromHostFunction()
    {
        var p = new Python();
        p.Bind("host_close", (_, _) =>
        {
            p.Dispose();
            Assert.Throws<ObjectDisposedException>(() => p.Eval("1"));
            return 7;
        });
        // The call in flight completes on the interpreter that is still alive, which is
        // finalized when it returns.
        Assert.Equal(8, Int64Of(MustEval(p, "host_close() + 1").Value));
        Assert.Throws<ObjectDisposedException>(() => p.Eval("1"));
    }

    [Fact]
    public void TheInstanceGoesOnAfterATrap()
    {
        var p = NewPy();
        MustEval(p, "kept = [1, 2, 3]");
        // abort() ends in the wasm `unreachable` instruction.
        for (int i = 0; i < 3; i++)
        {
            var e = Assert.Throws<PythonHostException>(() => p.Eval("import os\nos.abort()"));
            Assert.Contains("unreachable", e.Message);
            // The frames the trap abandoned are given back: deep calls still fit.
            MustEval(p, "def down(n): return n if n == 0 else down(n - 1)");
            Assert.Equal("[1, 2, 3, 0]", EvalRepr(p, "kept + [down(500)]"));
        }

        // An exception that crosses the guest's frames abandons them, as a trap does.
        p.Bind("host_fn", (_, _) => null);
        var handler = p.Raw.UserHandler;
        p.Raw.UserHandler = (_, _) => throw new InvalidOperationException("escaped");
        var escaped = Assert.Throws<PythonHostException>(() => p.Eval("host_fn()"));
        Assert.Contains("escaped", escaped.Message);
        p.Raw.UserHandler = handler;
        MustEval(p, "host_fn()");
        Assert.Equal("[1, 2, 3]", EvalRepr(p, "kept"));
    }

    [Fact]
    public void AnInterpreterThatExitedIsNotUsedAgain()
    {
        var p = NewPy();
        Assert.Throws<PythonExitException>(() => p.Eval("import os\nos._exit(3)"));
        var again = Assert.Throws<PythonHostException>(() => p.Eval("1 + 1"));
        Assert.Contains("ended", again.Message);
        // Another instance is unaffected.
        Assert.Equal("2", EvalRepr(NewPy(), "1 + 1"));
    }

    [Fact]
    public void DeepNativeRecursionRunsOnTheInterpreterStack()
    {
        // The repr of a list nested 60000 deep recurses in C code: far more host stack than a
        // thread of the default size has, and less than CPython's own guard allows.
        var p = NewPy();
        MustEval(p, "x = []\nfor i in range(60000):\n    x = [x]");
        Assert.Equal(120002, Int64Of(MustEval(p, "len(repr(x))").Value));
        // Unbounded recursion in Python code is a RecursionError.
        var r = p.Eval("def f(n):\n    return f(n + 1)\nf(0)");
        Assert.Equal("RecursionError", Assert.IsType<PythonError>(r.Error).Type);
        Assert.Equal("2", EvalRepr(p, "1 + 1"));
    }

    private static readonly AsyncLocal<string?> s_ambient = new();

    [Fact]
    public void HostFunctionSeesTheCallersExecutionContext()
    {
        var p = NewPy();
        p.Bind("host_ambient", (_, _) => s_ambient.Value);
        s_ambient.Value = "from-caller";
        Assert.Equal("from-caller", StrOf(MustEval(p, "host_ambient()").Value));
    }

    [Fact]
    public void SameInstanceFromManyThreads()
    {
        var p = NewPy();
        MustEval(p, "total = 0");
        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 50; i++) MustEval(p, "total += 1");
        });
        Assert.Equal("400", EvalRepr(p, "total"));
    }

    /// <summary>
    /// Instances on the default file system share the library's bytes and the bytecode of the
    /// modules compiled at start: none sees what another wrote, and a file put in a library
    /// file's place is what runs.
    /// </summary>
    [Fact]
    public void InstancesShareTheLibraryButNotWhatTheyWrite()
    {
        const string pyc = "/encodings/__pycache__/__init__.cpython-314.pyc";
        using (var first = new Python())
        {
            Assert.True(PythonFileSystem.SharedBytecodeFiles > 0);
            // This instance ruins the bytecode and a library file, in its own file system.
            MustEval(first, $"open('{pyc}', 'wb').write(b'junk')");
            MustEval(first, "open('/colorsys.py', 'a').write('\\nMARK = 1\\n')");
            MustEval(first, "open('/keyword.py', 'w').write('kwlist = []\\n')");
        }

        using (var second = new Python())
        {
            MustEval(second, "import sys, os, ast, encodings, colorsys, keyword");
            Assert.Equal("True", EvalRepr(second, $"os.path.getsize('{pyc}') > 1000"));
            Assert.Equal($"'{pyc}'", EvalRepr(second, "encodings.__cached__"));
            Assert.Equal("[1, 2]", EvalRepr(second, "ast.literal_eval('[1, 2]')"));
            Assert.Equal("False", EvalRepr(second, "hasattr(colorsys, 'MARK')"));
            Assert.Equal("True", EvalRepr(second, "'while' in keyword.kwlist"));
        }

        // A module of the application's in a library module's place is compiled, not taken from the bytecode.
        var fs = PythonFileSystem.NewStdlibMemory();
        byte[] source = fs.ReadFile("ast.py")!;
        fs.AddFile("ast.py", [.. source, .. "\nMARK = 42\n"u8]);
        using var third = new Python(new PythonConfig { FileSystem = fs });
        MustEval(third, "import ast");
        Assert.Equal("42", EvalRepr(third, "ast.MARK"));
    }
}
