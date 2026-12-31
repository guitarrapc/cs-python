using System.Text;

namespace CsPython;

/// <summary>
/// A <c>python</c>-compatible command on top of the interpreter, as a library: a program embeds
/// the command by calling <see cref="Run(IReadOnlyList{string}, Stream, Stream, Stream)"/> with its own arguments and streams. Supported:
/// <c>python -c command [args...]</c>, <c>python -m module [args...]</c>,
/// <c>python file.py [args...]</c>, a program on standard input (no argument, or <c>-</c>), the
/// interactive mode and <c>-V</c>, each with <c>sys.argv</c> set and the code run in the real
/// <c>__main__</c> module.
/// </summary>
public static class PythonCli
{
    private const string Usage = "usage: python [-V] [-c cmd | -m mod | file | -] [arg] ...";

    /// <summary>
    /// The configuration the command starts from: the host's file system with the embedded
    /// standard library mounted on it from memory, and every capability allowed. <c>python</c> does not
    /// sandbox, so neither does the command; the library's default configuration refuses these instead.
    /// </summary>
    public static PythonConfig HostConfig() => new()
    {
        FileSystem = PythonFileSystem.Host(),
        StdlibDir = PythonFileSystem.StdlibMount,
        StdlibFileSystem = PythonFileSystem.NewStdlibMemory(),
        Dial = (_, _, _, _) => true,
        Resolve = _ => true,
        Exec = (_, _) => true,
    };

    /// <summary>
    /// Runs a python-style invocation and returns the process exit code, by CPython's
    /// conventions: 0 on success, 1 on an uncaught exception, 2 on a command-line or file-open
    /// error, and the requested status on <c>sys.exit()</c>.
    /// </summary>
    /// <param name="args">The arguments, the program name first.</param>
    /// <param name="stdin">What the program reads as <c>sys.stdin</c>.</param>
    /// <param name="stdout">Receives the program's standard output as it is produced.</param>
    /// <param name="stderr">Receives the program's standard error, and the command's own messages.</param>
    /// <remarks>Nothing is written to the host process's own streams, so the command can run inside another program.</remarks>
    public static int Run(IReadOnlyList<string> args, Stream stdin, Stream stdout, Stream stderr) =>
        Run(args, stdin, stdout, stderr, interactive: false);

    /// <summary>
    /// <see cref="Run(IReadOnlyList{string}, Stream, Stream, Stream)"/>, saying whether
    /// <paramref name="stdin"/> is a terminal: with no command, module or file, <c>python</c>
    /// then prompts for statements and runs them one by one (the interactive mode), instead of
    /// reading the whole of it as one program.
    /// </summary>
    public static int Run(IReadOnlyList<string> args, Stream stdin, Stream stdout, Stream stderr, bool interactive)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (!TryParse(args, out var inv, out string? problem))
        {
            Write(stderr, $"python: {problem}\n{Usage}\n");
            return 2;
        }

        if (inv.Version)
        {
            Write(stdout, $"Python {PythonWasm2Cs.PythonStdlib.PythonVersion}\n");
            return 0;
        }

        // File mode: a missing file is reported as CPython reports it (exit 2), before an
        // interpreter is started.
        if (inv.File != null)
        {
            string full = Path.GetFullPath(inv.File);
            if (!File.Exists(full))
            {
                Write(stderr, $"python: can't open file \"{full}\": [Errno 2] No such file or directory\n");
                return 2;
            }
            inv = inv with { File = PythonFileSystem.GuestPath(full) };
        }

        // pip cannot run in the interpreter; its install of pure-Python wheels is done here.
        if (inv.Module == "pip") return Pip(inv.Args, stdout, stderr);

        Python python;
        try
        {
            var host = HostConfig();
            var env = new List<string>();
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) env.Add(e.Key + "=" + e.Value);
            python = new Python(new PythonConfig
            {
                FileSystem = host.FileSystem,
                StdlibDir = host.StdlibDir,
                StdlibFileSystem = host.StdlibFileSystem,
                Dial = host.Dial,
                Resolve = host.Resolve,
                Exec = host.Exec,
                Stdin = stdin,
                Stdout = stdout,
                Stderr = stderr,
                Env = env,
            });
        }
        catch (Exception e)
        {
            Write(stderr, $"python: failed to start interpreter: {e.Message}\n");
            return 1;
        }

        using (python)
        {
            try
            {
                // The program starts in the directory the command was started in, as a python
                // process does, so that its relative paths are the host's.
                try
                {
                    python.Import("os").CallMethod("chdir", PythonFileSystem.GuestPath(Environment.CurrentDirectory));
                }
                catch (Exception e) when (e is PythonError or ArgumentException)
                {
                    // A directory the guest cannot name (a UNC path) or enter: it stays at the root.
                }
                if (Directory.Exists(SitePackages)) python.AddPath(PythonFileSystem.GuestPath(SitePackages));
                if (inv.File != null) python.RunFile(inv.File, inv.Args);
                else if (inv.Module != null) RunModule(python, inv.Module, inv.Args);
                else if (inv.Command != null) RunCommand(python, inv.Command, "<string>", "-c", inv.Args);
                else if (interactive) Interact(python, inv.Args);
                else RunCommand(python, new StreamReader(stdin, new UTF8Encoding(false)).ReadToEnd(), "<stdin>", inv.Stdin!, inv.Args);
                return 0;
            }
            catch (Exception e)
            {
                return Report(stderr, e);
            }
            finally
            {
                stdout.Flush();
                stderr.Flush();
            }
        }
    }

    /// <summary>
    /// Where <c>-m pip install</c> puts packages without <c>--target</c>, and what the command adds
    /// to <c>sys.path</c> when it exists: <c>CSPYTHON_SITE_PACKAGES</c>, or
    /// <c>cspython/site-packages</c> under the user's local application data.
    /// </summary>
    public static string SitePackages =>
        Environment.GetEnvironmentVariable("CSPYTHON_SITE_PACKAGES") is { Length: > 0 } dir ? Path.GetFullPath(dir)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "cspython", "site-packages");

    /// <summary>
    /// <c>python -m pip install [-t dir] [-r file] requirement...</c>, by the host
    /// (<see cref="PythonPackages"/>): pure-Python wheels from PyPI, with what they require.
    /// </summary>
    private static int Pip(IReadOnlyList<string> args, Stream stdout, Stream stderr)
    {
        const string usage = "usage: python -m pip install [-t <dir>] [-r <requirements file>] <requirement>...\n" +
            "Only install is implemented, for pure-Python wheels: the interpreter loads no compiled extension module.\n";
        if (args.Count == 0 || args[0] != "install")
        {
            Write(stderr, usage);
            return 2;
        }
        string target = SitePackages;
        var requirements = new List<string>();
        try
        {
            for (int i = 1; i < args.Count; i++)
            {
                string a = args[i];
                if (a is "-t" or "--target" && i + 1 < args.Count) target = Path.GetFullPath(args[++i]);
                else if (a.StartsWith("--target=", StringComparison.Ordinal)) target = Path.GetFullPath(a["--target=".Length..]);
                else if (a is "-r" or "--requirement" && i + 1 < args.Count)
                {
                    foreach (string line in File.ReadLines(args[++i]))
                    {
                        string r = line.Split(" #")[0].Trim();
                        if (r.Length > 0 && r[0] != '#' && r[0] != '-') requirements.Add(r);
                    }
                }
                else if (a.StartsWith('-'))
                {
                    Write(stderr, $"python: pip option {a} is not implemented\n{usage}");
                    return 2;
                }
                else requirements.Add(a);
            }
            if (requirements.Count == 0)
            {
                Write(stderr, usage);
                return 2;
            }
            var wheels = PythonPackages.ResolveAsync(requirements).GetAwaiter().GetResult();
            foreach (var w in wheels)
            {
                using var s = new MemoryStream(w.Data, writable: false);
                PythonPackages.InstallWheel(s, target);
            }
            Write(stdout, $"Successfully installed {string.Join(' ', wheels.Select(w => w.Name + "-" + w.Version))}\nin {target}\n");
            return 0;
        }
        catch (Exception e) when (e is PythonHostException or HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            Write(stderr, (e is PythonHostException ? "" : "python: pip install failed: ") + e.Message + "\n");
            return 1;
        }
        finally
        {
            stdout.Flush();
            stderr.Flush();
        }
    }

    /// <summary>
    /// <c>python -c command args...</c>: <c>sys.argv</c> is <c>-c</c> and the arguments, and the
    /// command runs in <c>__main__</c> through <c>builtins.exec</c>, so its output goes to the
    /// configured stdout instead of being captured.
    /// </summary>
    private static void RunCommand(Python p, string command, string filename, string argv0, IReadOnlyList<string> args)
    {
        SetArgv(p, argv0, args);
        Value globals = p.Import("__main__").Attr("__dict__");
        var builtins = p.Import("builtins");
        Value code = builtins.CallMethod("compile", command, filename, "exec");
        Flushed(p, () => builtins.CallMethod("exec", code, globals));
    }

    /// <summary>
    /// <c>python -m module args...</c>: the module is found on <c>sys.path</c>, the current
    /// directory first, and run as <c>__main__</c>, with its file as <c>sys.argv[0]</c>.
    /// </summary>
    private static void RunModule(Python p, string module, IReadOnlyList<string> args)
    {
        SetArgv(p, "-m", args);
        var runpy = p.Import("runpy");
        Flushed(p, () => runpy.CallMethod("_run_module_as_main", module));
    }

    /// <summary>
    /// The interactive mode: the <c>code</c> module's console in <c>__main__</c>, which prompts
    /// on stdout, reads a statement from stdin and prints the value of an expression.
    /// </summary>
    private static void Interact(Python p, IReadOnlyList<string> args)
    {
        SetArgv(p, "", args);
        Value globals = p.Import("__main__").Attr("__dict__");
        var sys = p.Import("sys");
        string banner = $"Python {((StrValue)sys.Attr("version")).Value} on {((StrValue)sys.Attr("platform")).Value} (cs-python)\n" +
            "Type \"help\", \"copyright\", \"credits\" or \"license\" for more information.";
        var code = p.Import("code");
        Flushed(p, () => code.CallMethod("interact", new Kwarg("banner", banner), new Kwarg("local", globals), new Kwarg("exitmsg", "")));
    }

    /// <summary><c>sys.argv</c>, and the current directory first on <c>sys.path</c> as <c>python</c> has it.</summary>
    private static void SetArgv(Python p, string argv0, IReadOnlyList<string> args)
    {
        var argv = new Value[args.Count + 1];
        argv[0] = Value.Of(argv0);
        for (int i = 0; i < args.Count; i++) argv[i + 1] = Value.Of(args[i]);
        var sys = p.Import("sys");
        sys.SetAttr("argv", p.NewList(argv));
        ((ObjectValue)sys.Attr("path")).CallMethod("insert", 0, "");
    }

    /// <summary>Runs the program and delivers its buffered output, before its failure is reported.</summary>
    private static void Flushed(Python p, Action run)
    {
        try
        {
            run();
        }
        catch (Exception e) when (e is PythonError or PythonExitException)
        {
            // The program's buffered output is delivered before its traceback is reported.
            try
            {
                p.FlushStdio();
            }
            catch (Exception f) when (f is PythonError or PythonExitException)
            {
            }
            throw;
        }
        p.FlushStdio();
    }

    /// <summary>
    /// Maps how a run ended onto the conventions of a python process and prints what the
    /// interpreter would have: the traceback of an uncaught exception (exit 1), or nothing for
    /// <c>sys.exit()</c> (its status).
    /// </summary>
    private static int Report(Stream stderr, Exception error)
    {
        if (Python.ExitCode(error) is int code) return code;
        if (error is PythonError pe)
        {
            string tb = pe.Traceback.Length == 0 ? pe.Message : pe.Traceback;
            Write(stderr, tb.EndsWith('\n') ? tb : tb + "\n");
            return 1;
        }
        // A failure of the host (a trap, a malformed response), not a Python exception.
        Write(stderr, $"python: {error.Message}\n");
        return 1;
    }

    private static void Write(Stream s, string text)
    {
        s.Write(Encoding.UTF8.GetBytes(text));
        s.Flush();
    }

    /// <summary>What to run: a command, a module, a file, or standard input (<c>Stdin</c> is its <c>sys.argv[0]</c>).</summary>
    private readonly record struct Invocation(string? Command, string? Module, string? File, string? Stdin, bool Version, IReadOnlyList<string> Args);

    /// <summary>The subset of CPython's argument grammar the command takes.</summary>
    private static bool TryParse(IReadOnlyList<string> args, out Invocation inv, out string? problem)
    {
        inv = default;
        problem = null;
        string[] rest = [.. args.Skip(1)];
        if (rest.Length == 0)
        {
            inv = new Invocation(null, null, null, "", false, []);
        }
        else if (rest[0] == "-")
        {
            inv = new Invocation(null, null, null, "-", false, rest[1..]);
        }
        else if (rest[0] is "-V" or "--version")
        {
            inv = new Invocation(null, null, null, null, true, []);
        }
        else if (rest[0] == "-m")
        {
            if (rest.Length < 2)
            {
                problem = "argument expected for the -m option";
                return false;
            }
            inv = new Invocation(null, rest[1], null, null, false, rest[2..]);
        }
        else if (rest[0].StartsWith("-m", StringComparison.Ordinal))
        {
            inv = new Invocation(null, rest[0][2..], null, null, false, rest[1..]);
        }
        else if (rest[0] == "-c")
        {
            if (rest.Length < 2)
            {
                problem = "argument expected for the -c option";
                return false;
            }
            inv = new Invocation(rest[1], null, null, null, false, rest[2..]);
        }
        else if (rest[0].StartsWith("-c", StringComparison.Ordinal))
        {
            inv = new Invocation(rest[0][2..], null, null, null, false, rest[1..]);
        }
        else if (rest[0].StartsWith('-'))
        {
            problem = $"unsupported option \"{rest[0]}\"";
            return false;
        }
        else
        {
            inv = new Invocation(null, null, rest[0], null, false, rest[1..]);
        }
        return true;
    }
}
