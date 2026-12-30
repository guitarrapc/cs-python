using Wasm2Cs.Wasi;

namespace CsPython;

/// <summary>
/// The outcome of one <see cref="Python.Eval"/>: the value of the code and its Python-level error
/// state. An uncaught exception is a fact about the evaluation, so it is reported here in
/// <see cref="Error"/>; <see cref="Python.Eval"/> itself throws only for failures of the host.
/// </summary>
/// <param name="Value">
/// The value of the source's last statement when that is an expression statement (the REPL's
/// "value of the last line"), <c>None</c> otherwise. Meaningful when <see cref="Error"/> is null.
/// </param>
/// <param name="Error">
/// Null when the code completed; a <see cref="PythonError"/> for an uncaught exception, a
/// <see cref="PythonExitException"/> for an uncaught <c>SystemExit</c>.
/// </param>
/// <param name="Stdout">What the code wrote to <c>sys.stdout</c>, which is captured for the duration of the evaluation.</param>
/// <param name="Stderr">What the code wrote to <c>sys.stderr</c>.</param>
public sealed record PythonResult(Value Value, Exception? Error, string Stdout, string Stderr)
{
    /// <summary>Throws <see cref="Error"/> when the code raised or exited, and returns this result otherwise.</summary>
    public PythonResult ThrowIfError() => Error is null ? this : throw Error;
}

/// <summary>
/// A function of the host that Python code can call. <paramref name="args"/> is the call's
/// positional arguments and <paramref name="kwargs"/> its keyword arguments, as typed values
/// (objects arrive as handles); the result becomes the call's return value (null is <c>None</c>).
/// </summary>
/// <remarks>
/// <para>
/// An exception the function throws is raised in the caller: a <see cref="PythonError"/> that
/// carries a live <see cref="PythonError.Value"/> (also as an inner exception) re-raises that
/// exact exception instance, any other exception raises <c>RuntimeError</c> with its message.
/// </para>
/// <para>
/// The function may call back into the instance (<see cref="Python.Eval"/>, calls, value
/// operations): the instance's lock is released while it runs, so an entry from the function's
/// own thread or from another thread runs as a nested call. A function that waits for something
/// only the code that started the outer call can provide waits forever.
/// </para>
/// <para>
/// The function runs on the interpreter's thread (see <see cref="PythonConfig.StackBytes"/>),
/// not on the thread that called into the instance, with that caller's
/// <see cref="ExecutionContext"/> (its <see cref="AsyncLocal{T}"/> values). A lock the calling
/// thread holds is not held there.
/// </para>
/// </remarks>
public delegate Value? HostFunction(IReadOnlyList<Value> args, IReadOnlyDictionary<string, Value> kwargs);

/// <summary>
/// One isolated CPython interpreter: CPython compiled to WebAssembly and translated to C#, with
/// its own memory, file system view and environment. No native code, no system Python.
/// </summary>
/// <remarks>
/// <para>
/// Calls into one instance are serialized; separate instances are independent and run
/// concurrently on different threads.
/// </para>
/// <para>
/// Every method that takes a <see cref="CancellationToken"/> runs Python code. Canceling the
/// token while the code runs raises <c>KeyboardInterrupt</c> at the next backward jump of the
/// bytecode (CPython's own eval-breaker mechanism, tripped by a write into the instance's memory
/// from the canceling thread), and the method throws <see cref="OperationCanceledException"/>;
/// the instance stays usable. One long-running operation of C code is not preempted until it
/// returns to the interpreter loop.
/// </para>
/// <para>
/// A WebAssembly trap during a call (a recursion that exhausts the host's stack is one) throws
/// <see cref="PythonHostException"/>; the instance goes on with what the call left, and
/// what the call held when it was abandoned is not released: after a trap, prefer a new instance. An
/// interpreter that ended itself (<c>os._exit</c>, a signal) is not used again: every later call throws.
/// </para>
/// <para>
/// The interpreter's code runs on pooled threads with a large stack
/// (<see cref="PythonConfig.StackBytes"/>): a call into an instance hands the work to one and
/// waits for it.
/// </para>
/// </remarks>
public sealed partial class Python : IDisposable
{
    internal readonly Instance Raw;
    private readonly IWasiFileSystem _fileSystem;
    private readonly HashSet<string> _siteDirectories = new(StringComparer.Ordinal);

    // The functions bound for Python code, by the id their Python function objects carry.
    private readonly Lock _functionsLock = new();
    private readonly Dictionary<int, HostFunction> _functions = [];
    private int _nextFunctionId;

    /// <summary>Starts an interpreter with the default configuration: fully sandboxed, on a private in-memory file system that holds the standard library.</summary>
    public Python() : this(new PythonConfig())
    {
    }

    /// <summary>Starts an interpreter with <paramref name="config"/>.</summary>
    /// <exception cref="PythonHostException">The interpreter did not start.</exception>
    public Python(PythonConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        IWasiFileSystem fs = config.FileSystem ?? PythonFileSystem.NewStdlibMemory();
        string stdlibDir = string.IsNullOrEmpty(config.StdlibDir) ? "/" : config.StdlibDir;
        _fileSystem = fs;
        Raw = new Instance(config, fs, stdlibDir) { UserHandler = HandleUserCallback };
        if (config.FileSystem == null && fs is MemoryFileSystem own && PythonFileSystem.WantsStartupBytecode)
        {
            // The first Eval imports what evaluating needs (ast): done here, on nothing, for its
            // bytecode to be with what the start left. No instance can tell: seeing takes an Eval.
            Eval("None");
            PythonFileSystem.TakeStartupBytecode(own);
        }
        if (config.Exec != null)
        {
            var setup = Eval(SubprocessSetup);
            if (setup.Error != null)
            {
                Dispose();
                throw new PythonHostException("python: the subprocess setup failed: " + setup.Error.Message);
            }
        }
    }

    /// <summary>
    /// Installs a pure-Python wheel (a <c>.whl</c> file, as <see cref="PythonPackages.ResolveAsync"/>
    /// downloads them) into <paramref name="directory"/> of the instance's file system and puts
    /// the directory on <c>sys.path</c>: what <c>pip install</c> does, done by the host.
    /// </summary>
    /// <param name="wheel">The wheel: a zip archive.</param>
    /// <param name="directory">
    /// The guest directory to install to. Null means <see cref="PythonPackages.DefaultSitePackages"/>
    /// on an in-memory file system; on any other file system the directory must be given (the
    /// default would be a directory at the root of the host's).
    /// </param>
    /// <exception cref="PythonHostException">The wheel is not pure Python (it holds or needs compiled code), or could not be written.</exception>
    public void InstallWheel(Stream wheel, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(wheel);
        if (directory == null && _fileSystem is not MemoryFileSystem)
            throw new ArgumentException("the instance is not on an in-memory file system: say which directory to install to", nameof(directory));
        directory ??= PythonPackages.DefaultSitePackages;
        PythonPackages.InstallWheel(wheel, _fileSystem, directory);
        string path = "/" + directory.Trim('/');
        if (_siteDirectories.Add(path)) AddPath(path);
        Eval("import importlib\nimportlib.invalidate_caches()").ThrowIfError();
    }

    /// <summary>Installs each of <paramref name="wheels"/> (<see cref="InstallWheel(Stream, string?)"/>).</summary>
    public void InstallWheels(IEnumerable<PythonWheel> wheels, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(wheels);
        foreach (var w in wheels)
        {
            using var s = new MemoryStream(w.Data, writable: false);
            InstallWheel(s, directory);
        }
    }

    /// <summary>
    /// The interpreter cannot fork: <c>subprocess</c> starts a program with <c>posix_spawn</c>,
    /// which takes a path, and fails on a bare name (<c>subprocess.run(["uname"])</c>), which a
    /// python process looks up on <c>PATH</c>. When <c>subprocess</c> is first imported, its
    /// <c>Popen._execute_child</c> is wrapped to do that lookup. Nothing is imported before.
    /// </summary>
    private const string SubprocessSetup = """
        def _cs_python_setup():
            import sys

            def patch(module):
                popen = getattr(module, 'Popen', None)
                if popen is None or getattr(module, '_can_fork_exec', True):
                    return
                inner = popen._execute_child

                def _execute_child(self, args, executable, preexec_fn, close_fds, pass_fds, cwd, env, startupinfo, creationflags, shell, *rest):
                    if executable is None and not shell:
                        import os, shutil
                        first = args if isinstance(args, (str, bytes, os.PathLike)) else (args[0] if args else None)
                        if first is not None:
                            name = os.fsdecode(first)
                            if name and not os.path.dirname(name):
                                found = shutil.which(name, path=(os.environ if env is None else env).get('PATH'))
                                if not found:
                                    import errno
                                    raise FileNotFoundError(errno.ENOENT, os.strerror(errno.ENOENT), name)
                                executable = found
                    return inner(self, args, executable, preexec_fn, close_fds, pass_fds, cwd, env, startupinfo, creationflags, shell, *rest)

                popen._execute_child = _execute_child

            class Finder:
                @staticmethod
                def find_spec(name, path=None, target=None):
                    if name != 'subprocess':
                        return None
                    sys.meta_path.remove(Finder)
                    import importlib.util
                    spec = importlib.util.find_spec(name)
                    if spec is None or spec.loader is None:
                        return spec
                    loader = spec.loader

                    class Loader:
                        def create_module(self, spec):
                            return loader.create_module(spec)

                        def exec_module(self, module):
                            spec.loader = loader
                            module.__loader__ = loader
                            loader.exec_module(module)
                            patch(module)

                    spec.loader = Loader()
                    return spec

            sys.meta_path.insert(0, Finder)

        _cs_python_setup()
        del _cs_python_setup
        """;

    /// <summary>Starts an interpreter with <paramref name="config"/>; the same as the constructor.</summary>
    public static Python Create(PythonConfig? config = null) => new(config ?? new PythonConfig());

    /// <summary>Whether <see cref="Dispose"/> has run.</summary>
    public bool IsDisposed => Raw.Closed;

    /// <summary>
    /// Compiles and runs <paramref name="source"/> in the instance's persistent <c>__main__</c>
    /// namespace and returns the structured result. An uncaught exception is reported in
    /// <see cref="PythonResult.Error"/>, not thrown.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; the code was interrupted.</exception>
    /// <exception cref="PythonHostException">A failure of the host: a WebAssembly trap, a malformed response.</exception>
    /// <exception cref="ObjectDisposedException">The instance is disposed.</exception>
    public PythonResult Eval(string source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var req = new ByteBuilder(source.Length + 32);
        req.PbUInt64(1, Raw.Handle);
        req.PbString(2, source);
        byte[] resp = Raw.ValueOp(Instance.MidEval, req, cancellationToken, out bool interrupted);
        return DecodeEvalResult(resp, interrupted, cancellationToken);
    }

    /// <summary>
    /// Runs the script at <paramref name="path"/> (a path inside the instance's file system) as
    /// <c>__main__</c>, the way <c>python path args...</c> does: <c>sys.argv</c> is the path and
    /// <paramref name="args"/>, the script's directory heads <c>sys.path</c>, and <c>__file__</c>
    /// and <c>__name__</c> are set. Output is not captured: it goes to
    /// <see cref="PythonConfig.Stdout"/> and <see cref="PythonConfig.Stderr"/>, flushed when the
    /// script ends.
    /// </summary>
    /// <exception cref="PythonError">The script raised an exception it did not catch.</exception>
    /// <exception cref="PythonExitException">The script ended with <c>SystemExit</c>, also with status 0.</exception>
    public void RunFile(string path, IReadOnlyList<string>? args = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        AddPath([GuestDirectoryName(path)], cancellationToken);
        var sys = Import("sys", cancellationToken);
        var argv = new Value[(args?.Count ?? 0) + 1];
        argv[0] = Value.Of(path);
        for (int i = 1; i < argv.Length; i++) argv[i] = Value.Of(args![i - 1]);
        sys.SetAttr("argv", NewList(cancellationToken, argv), cancellationToken);
        var runpy = Import("runpy", cancellationToken);
        try
        {
            runpy.CallMethod("run_path", cancellationToken, path, new Kwarg("run_name", "__main__"));
        }
        catch (Exception e) when (e is PythonError or PythonExitException)
        {
            // What the script printed is delivered before the caller reports its failure.
            try
            {
                FlushStdio(cancellationToken);
            }
            catch (Exception f) when (f is PythonError or PythonExitException)
            {
            }
            throw;
        }
        FlushStdio(cancellationToken);
    }

    private static string GuestDirectoryName(string path)
    {
        int i = path.LastIndexOf('/');
        if (i < 0) return ".";
        string dir = path[..i].TrimEnd('/');
        return dir.Length == 0 ? "/" : dir;
    }

    /// <summary>
    /// Flushes <c>sys.stdout</c> and <c>sys.stderr</c> to <see cref="PythonConfig.Stdout"/> and
    /// <see cref="PythonConfig.Stderr"/>. <see cref="Eval"/> captures printed output itself; code
    /// run through calls writes to the real, block-buffered streams, which a Python process
    /// flushes only at exit: call this when the output should be visible earlier.
    /// </summary>
    public void FlushStdio(CancellationToken cancellationToken = default)
    {
        var sys = Import("sys", cancellationToken);
        foreach (string name in (ReadOnlySpan<string>)["stdout", "stderr"])
        {
            // sys.stdout may be None, or closed by the program (python -m json.tool closes it).
            if (sys.Attr(name, cancellationToken) is not ObjectValue stream) continue;
            if (stream.Attr("closed", cancellationToken) is BoolValue { Value: true }) continue;
            stream.CallMethod("flush", cancellationToken);
        }
    }

    /// <summary>Prepends directories (paths inside the instance's file system) to <c>sys.path</c>, in the order given, so that modules in them can be imported.</summary>
    public void AddPath(params ReadOnlySpan<string> directories) => AddPath(directories.ToArray(), CancellationToken.None);

    /// <summary>Prepends directories (paths inside the instance's file system) to <c>sys.path</c>, in the order given.</summary>
    public void AddPath(IReadOnlyList<string> directories, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(directories);
        if (directories.Count == 0) return;
        var path = Import("sys", cancellationToken).Attr("path", cancellationToken) as ListValue
            ?? throw new PythonHostException("python: sys.path is not a list");
        for (int i = directories.Count - 1; i >= 0; i--)
            path.CallMethod("insert", cancellationToken, 0, directories[i]);
    }

    /// <summary>
    /// <c>import name</c>; a dotted name imports the leaf module. <c>Import("__main__")</c> is the
    /// namespace <see cref="Eval"/> runs in.
    /// </summary>
    /// <exception cref="PythonError">The import raised, such as <c>ModuleNotFoundError</c>.</exception>
    public ModuleValue Import(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var req = new ByteBuilder();
        req.PbUInt64(1, Raw.Handle);
        req.PbName(2, name);
        byte[] resp = Raw.ValueOp(Instance.MidImport, req, cancellationToken, out bool interrupted);
        return Expect<ModuleValue>(DecodeNodeResult(resp, interrupted, cancellationToken), "import " + name);
    }

    /// <summary>Makes a Python <c>list</c> of the elements in one crossing; a null element is <c>None</c>.</summary>
    public ListValue NewList(params ReadOnlySpan<Value?> elements) => NewList(CancellationToken.None, elements);

    /// <summary>Makes a Python <c>list</c> of the elements in one crossing.</summary>
    public ListValue NewList(CancellationToken cancellationToken, params ReadOnlySpan<Value?> elements) =>
        NewAggregate<ListValue>(Instance.MidNewList, elements, cancellationToken);

    /// <summary>Makes a Python <c>tuple</c> of the elements in one crossing; a null element is <c>None</c>.</summary>
    public TupleValue NewTuple(params ReadOnlySpan<Value?> elements) => NewTuple(CancellationToken.None, elements);

    /// <summary>Makes a Python <c>tuple</c> of the elements in one crossing.</summary>
    public TupleValue NewTuple(CancellationToken cancellationToken, params ReadOnlySpan<Value?> elements) =>
        NewAggregate<TupleValue>(Instance.MidNewTuple, elements, cancellationToken);

    /// <summary>Makes a Python <c>set</c> of the elements in one crossing; a null element is <c>None</c>.</summary>
    public SetValue NewSet(params ReadOnlySpan<Value?> elements) => NewSet(CancellationToken.None, elements);

    /// <summary>Makes a Python <c>set</c> of the elements in one crossing.</summary>
    public SetValue NewSet(CancellationToken cancellationToken, params ReadOnlySpan<Value?> elements) =>
        NewAggregate<SetValue>(Instance.MidNewSet, elements, cancellationToken);

    /// <summary>Makes a Python <c>frozenset</c> of the elements in one crossing; a null element is <c>None</c>.</summary>
    public FrozenSetValue NewFrozenSet(params ReadOnlySpan<Value?> elements) => NewFrozenSet(CancellationToken.None, elements);

    /// <summary>Makes a Python <c>frozenset</c> of the elements in one crossing.</summary>
    public FrozenSetValue NewFrozenSet(CancellationToken cancellationToken, params ReadOnlySpan<Value?> elements) =>
        NewAggregate<FrozenSetValue>(Instance.MidNewFrozenSet, elements, cancellationToken);

    /// <summary>Makes a Python <c>dict</c> of the items in one crossing.</summary>
    public DictValue NewDict(params ReadOnlySpan<DictItem> items) => NewDict(CancellationToken.None, items);

    /// <summary>Makes a Python <c>dict</c> of the items in one crossing.</summary>
    public DictValue NewDict(CancellationToken cancellationToken, params ReadOnlySpan<DictItem> items)
    {
        var flat = new Value?[items.Length * 2];
        for (int i = 0; i < items.Length; i++)
        {
            flat[2 * i] = items[i].Key;
            flat[2 * i + 1] = items[i].Value;
        }
        return NewAggregate<DictValue>(Instance.MidNewDict, flat, cancellationToken);
    }

    private T NewAggregate<T>(int mid, ReadOnlySpan<Value?> elements, CancellationToken ct) where T : ObjectValue
    {
        Value?[] copy = elements.ToArray();
        var req = new ByteBuilder();
        req.PbUInt64(1, Raw.Handle);
        req.PbBuffer(2, EncodeList(copy).Span);
        byte[] resp = Raw.ValueOp(mid, req, ct, out bool interrupted);
        GC.KeepAlive(copy);
        return Expect<T>(DecodeNodeResult(resp, interrupted, ct), "new aggregate");
    }

    private static T Expect<T>(Value v, string what) where T : Value =>
        v as T ?? throw new PythonHostException($"python: {what}: value is {v.Kind.PythonName()}, not {typeof(T).Name}");

    /// <summary>
    /// If <paramref name="error"/> (a <see cref="PythonResult.Error"/>, or an exception a method
    /// threw) is the guest ending itself (an uncaught <c>SystemExit</c>), the exit status as
    /// CPython would report it to the shell: <c>None</c> is 0, an int is that int, anything else
    /// is 1. Null for any other exception, and for null.
    /// </summary>
    public static int? ExitCode(Exception? error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            if (e is PythonExitException x) return x.ExitCode;
            if (e is WasiExitException w) return w.ExitCode;
        }
        return null;
    }

    // ---- host functions ----------------------------------------------------------

    /// <summary>
    /// Makes <paramref name="function"/> a Python builtin function object named
    /// <paramref name="name"/> (its <c>__name__</c>). The function is an ordinary first-class
    /// Python value: pass it as an argument, store it in a data structure, set it as an
    /// attribute, or install it under a name with <see cref="Bind"/>. It stays callable for the
    /// life of the instance, whether or not the returned handle is kept.
    /// </summary>
    public FunctionValue NewFunction(string name, HostFunction function)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(function);
        Raw.EnsureDispatcher();
        int id;
        lock (_functionsLock)
        {
            id = ++_nextFunctionId;
            _functions[id] = function;
        }
        var req = new ByteBuilder();
        req.PbUInt64(1, Raw.Handle);
        req.PbName(2, name);
        req.PbInt32(4, id);
        byte[] resp = Raw.ValueOp(Instance.MidNewFunction, req, CancellationToken.None, out bool interrupted);
        return Expect<FunctionValue>(DecodeNodeResult(resp, interrupted, CancellationToken.None), "new function");
    }

    /// <summary>
    /// Makes <paramref name="function"/> callable from Python code as the global
    /// <paramref name="name"/> of <c>__main__</c>, the namespace <see cref="Eval"/> runs in.
    /// Binding the same name again replaces the function.
    /// </summary>
    public void Bind(string name, HostFunction function)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var f = NewFunction(name, function);
        Import("__main__").SetAttr(name, f);
    }

    private static readonly IReadOnlyDictionary<string, Value> NoKwargs = new Dictionary<string, Value>();

    /// <summary>
    /// Serves a call of a host function by Python code: the function's id, and the encoded
    /// positional list followed by the keyword list. Failures are reported in the response, as
    /// an exception for Python to raise.
    /// </summary>
    private byte[] HandleUserCallback(int functionId, byte[] request)
    {
        try
        {
            HostFunction? fn;
            lock (_functionsLock) _functions.TryGetValue(functionId, out fn);
            if (fn == null) return CallbackRaised(new InvalidOperationException($"no host function bound for id {functionId}"));

            var r = new NodeReader(request);
            uint count = r.U32();
            if (r.Failed || count > (uint)request.Length) return CallbackRaised(new InvalidDataException("decode arguments: malformed argument list"));
            var args = new Value[count];
            for (int i = 0; i < args.Length; i++) args[i] = DecodeNode(r);
            IReadOnlyDictionary<string, Value> kwargs = NoKwargs;
            uint kwCount = r.U32();
            if (kwCount > 0 && !r.Failed)
            {
                var d = new Dictionary<string, Value>((int)Math.Min(kwCount, 64));
                for (uint i = 0; i < kwCount; i++)
                {
                    string name = r.LenString();
                    d[name] = DecodeNode(r);
                }
                kwargs = d;
            }
            Value? result = fn(args, kwargs);
            var b = new ByteBuilder();
            b.U8(Wire.Ok);
            EncodeValue(b, result);
            GC.KeepAlive(result);
            return b.ToArray();
        }
        catch (Exception e)
        {
            return CallbackRaised(e);
        }
    }

    /// <summary>
    /// The raised response of a host function: a <see cref="PythonError"/> that holds a live
    /// exception instance of this interpreter is re-raised as that instance, anything else as
    /// <c>RuntimeError</c> with the exception's message.
    /// </summary>
    private byte[] CallbackRaised(Exception error)
    {
        var b = new ByteBuilder();
        for (var e = error; e != null; e = e.InnerException)
        {
            if (e is PythonError { Value: { } live } && ReferenceEquals(live.Owner, this))
            {
                b.U8(Wire.Raised);
                b.U8(1);
                EncodeHandle(b, live);
                return b.ToArray();
            }
        }
        b.U8(Wire.Raised);
        b.U8(0);
        b.LenBytes(System.Text.Encoding.UTF8.GetBytes(error.Message));
        return b.ToArray();
    }

    /// <summary>
    /// Finalizes the interpreter and releases its memory. Every later call throws
    /// <see cref="ObjectDisposedException"/>, and outstanding handles become inert. When a call is
    /// still in flight (this was called by a host function, or from another thread), the
    /// interpreter is finalized when that call returns.
    /// </summary>
    public void Dispose() => Raw.Close();
}
