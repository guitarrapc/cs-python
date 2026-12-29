using System.Text;

namespace CsPython;

/// <summary>
/// A <c>python</c>-compatible command on top of the interpreter, as a library: a program embeds
/// the command by calling <see cref="Run"/> with its own arguments and streams. Supported:
/// <c>python -c command [args...]</c> and <c>python file.py [args...]</c>, both with
/// <c>sys.argv</c> set and the code run in the real <c>__main__</c> module. Module mode
/// (<c>-m</c>) and the interactive mode are usage errors.
/// </summary>
public static class PythonCli
{
    private const string Usage = "usage: python [-c cmd | file] [arg] ...";

    /// <summary>
    /// The configuration the command starts from: the host's file system with the embedded
    /// standard library extracted onto it, and every capability allowed. <c>python</c> does not
    /// sandbox, so neither does the command; the library's default configuration refuses these instead.
    /// </summary>
    public static PythonConfig HostConfig() => new()
    {
        FileSystem = PythonFileSystem.Host(),
        StdlibDir = GuestPath(PythonFileSystem.ExtractStdlib()),
        Dial = (_, _, _, _) => true,
        Resolve = _ => true,
        Exec = (_, _) => true,
    };

    /// <summary>The path of a host file inside <see cref="PythonFileSystem.Host"/>: from the root, with forward slashes.</summary>
    private static string GuestPath(string hostPath)
    {
        string full = Path.GetFullPath(hostPath);
        string root = Path.GetPathRoot(full) ?? "";
        return "/" + full[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
    }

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
    public static int Run(IReadOnlyList<string> args, Stream stdin, Stream stdout, Stream stderr)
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
            inv = inv with { File = GuestPath(full) };
        }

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
                if (inv.File != null) python.RunFile(inv.File, inv.Args);
                else RunCommand(python, inv.Command!, inv.Args);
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
    /// <c>python -c command args...</c>: <c>sys.argv</c> is <c>-c</c> and the arguments, and the
    /// command runs in <c>__main__</c> through <c>builtins.exec</c>, so its output goes to the
    /// configured stdout instead of being captured.
    /// </summary>
    private static void RunCommand(Python p, string command, IReadOnlyList<string> args)
    {
        var argv = new Value[args.Count + 1];
        argv[0] = Value.Of("-c");
        for (int i = 0; i < args.Count; i++) argv[i + 1] = Value.Of(args[i]);
        p.Import("sys").SetAttr("argv", p.NewList(argv));
        Value globals = p.Import("__main__").Attr("__dict__");
        var builtins = p.Import("builtins");
        Value code = builtins.CallMethod("compile", command, "<string>", "exec");
        try
        {
            builtins.CallMethod("exec", code, globals);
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

    private readonly record struct Invocation(string? Command, string? File, IReadOnlyList<string> Args);

    /// <summary>The subset of CPython's argument grammar the command takes.</summary>
    private static bool TryParse(IReadOnlyList<string> args, out Invocation inv, out string? problem)
    {
        inv = default;
        problem = null;
        string[] rest = [.. args.Skip(1)];
        if (rest.Length == 0)
        {
            problem = "no command or file given (interactive mode not supported yet)";
            return false;
        }
        if (rest[0] == "-c")
        {
            if (rest.Length < 2)
            {
                problem = "argument expected for the -c option";
                return false;
            }
            inv = new Invocation(rest[1], null, rest[2..]);
        }
        else if (rest[0].StartsWith("-c", StringComparison.Ordinal))
        {
            inv = new Invocation(rest[0][2..], null, rest[1..]);
        }
        else if (rest[0].StartsWith('-'))
        {
            problem = $"unsupported option \"{rest[0]}\"";
            return false;
        }
        else
        {
            inv = new Invocation(null, rest[0], rest[1..]);
        }
        return true;
    }
}
