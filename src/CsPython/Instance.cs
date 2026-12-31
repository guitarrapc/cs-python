using System.Collections.Concurrent;
using System.Net;
using System.Text;
using PythonWasm2Cs;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;

namespace CsPython;

/// <summary>
/// The machinery under one interpreter: the translated module, the bridge transport, the
/// handle-release queue, the cancellation watchdog and the dispatch of Python's calls to host functions.
/// </summary>
internal sealed unsafe class Instance : PythonModule.IEnv, PythonModule.IWasmify, GuestStack.IWork
{
    // The ids of the bridge exports (w_0_N), in the order the bridge declares them: alphabetical
    // over the functions of python-wasm's py.h.
    public const int MidAsyncExcAddr = 0, MidCall = 1, MidCallMethod = 2, MidClose = 3, MidContains = 4,
        MidDelItem = 5, MidDictGet = 6, MidDictItems = 7, MidDictKeys = 8, MidDictValues = 9, MidEval = 10,
        MidEvalBreakerAddr = 11, MidGetAttr = 12, MidGetItem = 13, MidImport = 14, MidIsInstance = 15,
        MidIter = 16, MidKeyboardInterruptObj = 17, MidLen = 18, MidListAppend = 19, MidNew = 20,
        MidNewDict = 21, MidNewFrozenSet = 22, MidNewFunction = 23, MidNewList = 24, MidNewSet = 25,
        MidNewTuple = 26, MidRelease = 27, MidRepr = 28, MidSetAdd = 29, MidSetDiscard = 30,
        MidSetHostDispatcher = 31, MidSetAttr = 32, MidSetItem = 33, MidStr = 34;

    /// <summary>CPython's _PY_ASYNC_EXCEPTION_BIT in the eval-breaker word.</summary>
    private const uint AsyncExceptionBit = 8;

    /// <summary>The callback id the guest dispatches its calls of host functions under.</summary>
    private const int CallbackId = 1;

    private readonly PythonModule _m;
    private readonly LinearMemory _mem;
    private readonly WasiPreview1 _wasi;
    private readonly ulong _h;
    private readonly int _stackBytes;

    // The linear-memory offsets of the main thread state's async_exc slot and eval_breaker word,
    // and the (immortal) KeyboardInterrupt class object: resolved once, so that a cancellation
    // can be delivered without a call into the busy instance.
    private readonly uint _asyncExcAddr, _breakerAddr, _kbdInterruptObj;

    // Serializes every entry into the module. It is released while a host function runs, so
    // that the function (or another thread) can enter again as a fully nested call.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The state below is guarded by _gate.
    private int _depth; // calls in flight, including those suspended in a host function
    private bool _finalized;
    private readonly List<InterruptState> _armed = [];

    private int _closed;
    private volatile Exception? _fault;

    private readonly Lock _dispatcherLock = new();
    private bool _dispatcherSet;

    private readonly Lock _relLock = new();
    private List<ulong> _pendingRel = [];

    /// <summary>Serves Python's calls of host functions: the function id and the encoded arguments, to the encoded response.</summary>
    public Func<int, byte[], byte[]>? UserHandler;

    public Instance(PythonConfig config, IWasiFileSystem fileSystem, string stdlibDir)
    {
        _stackBytes = GuestStack.Normalize(config.StackBytes);
        _wasi = BuildWasi(config, fileSystem);
        try
        {
            ulong? reserve = null;
            if (config.MaxMemoryBytes > 0) reserve = Math.Max((ulong)config.MaxMemoryBytes / LinearMemory.PageSize, 1);
            _m = new PythonModule(new PythonModule.Imports
            {
                WasiSnapshotPreview1 = new PythonModule.WasiImports(_wasi),
                Env = this,
                Wasmify = this,
                MemoryReservePages = reserve,
            });
            _mem = _m.memory;
        }
        catch
        {
            _wasi.Dispose();
            throw;
        }
        try
        {
            var init = new GuestStack.Call
            {
                Action = () =>
                {
                    try
                    {
                        _m._initialize();
                        _m.wasm_init();
                    }
                    catch (Exception e)
                    {
                        throw new PythonHostException("python: instance initialization failed: " + e.Message, e);
                    }
                },
            };
            GuestStack.Run(_stackBytes, this, ref init);

            var req = new ByteBuilder();
            req.PbString(1, stdlibDir);
            byte[] resp = Invoke(MidNew, req);
            _h = Pb.UInt64(resp, 1);
            if (_h == 0)
                throw new PythonHostException($"python: py_new returned 0 (interpreter initialization failed; check StdlibDir=\"{stdlibDir}\")");

            _asyncExcAddr = AddressOp(MidAsyncExcAddr);
            _breakerAddr = AddressOp(MidEvalBreakerAddr);
            _kbdInterruptObj = AddressOp(MidKeyboardInterruptObj);
            foreach (uint a in (ReadOnlySpan<uint>)[_asyncExcAddr, _breakerAddr])
            {
                if ((a & 3) != 0 || !_mem.TryCheck(a, 4))
                    throw new PythonHostException($"python: interrupt address 0x{a:x} is not a word of the instance's memory ({_mem.Size} bytes)");
            }
        }
        catch
        {
            _closed = 1;
            _finalized = true;
            _wasi.Dispose();
            _mem.Dispose();
            throw;
        }
    }

    /// <summary>Whether <see cref="Close"/> has run.</summary>
    public bool Closed => Volatile.Read(ref _closed) != 0;

    public ulong Handle => _h;

    // ---- WASI ----------------------------------------------------------------

    /// <summary>The host names the guest resolved, by the address each resolved to: what the connect policy is told beside the address.</summary>
    private sealed class ResolvedNames
    {
        private readonly ConcurrentDictionary<IPAddress, string> _names = new();

        public void Add(IPAddress address, string name) => _names[address] = name;

        public string NameOf(IPAddress address) => _names.TryGetValue(address, out var n) ? n : "";
    }

    private sealed class PolicyWasi(WasiConfig config, ResolvedNames names) : WasiPreview1(config)
    {
        public override int sock_getaddrinfo(LinearMemory memory, int nodePtr, int nodeLen, int outPtr)
        {
            int r = base.sock_getaddrinfo(memory, nodePtr, nodeLen, outPtr);
            if (r == 0 && nodeLen > 0 && memory.TryCheck((uint)nodePtr, (uint)nodeLen) && memory.TryCheck((uint)outPtr, 4))
            {
                string node = Encoding.UTF8.GetString(memory.Slice((uint)nodePtr, nodeLen));
                if (!IPAddress.TryParse(node, out _))
                    names.Add(new IPAddress(memory.Slice((uint)outPtr, 4)), node);
            }
            return r;
        }
    }

    /// <summary>The instance's WASI host. Every capability the configuration does not grant is refused.</summary>
    private static string MountPath(string? stdlibDir)
    {
        string path = "/" + (stdlibDir ?? "").Trim('/');
        if (path == "/" || stdlibDir![0] != '/' || path.Split('/').Any(p => p is "." or ".."))
            throw new ArgumentException("PythonConfig.StdlibFileSystem is mounted at StdlibDir, which must be an absolute path other than /", nameof(stdlibDir));
        return path;
    }

    private static WasiPreview1 BuildWasi(PythonConfig config, IWasiFileSystem fileSystem)
    {
        var names = new ResolvedNames();
        var dial = config.Dial;
        var resolve = config.Resolve;
        var exec = config.Exec;
        return new PolicyWasi(new WasiConfig
        {
            Args = ["python"],
            Environment = config.Env ?? [],
            Stdin = config.Stdin,
            Stdout = config.Stdout,
            Stderr = config.Stderr,
            Preopens = config.StdlibFileSystem is { } lib
                ? [new WasiPreopen("/", fileSystem), new WasiPreopen(MountPath(config.StdlibDir), lib)]
                : [new WasiPreopen("/", fileSystem)],
            AllowConnect = dial == null ? null : ep => ep is IPEndPoint ip && dial("tcp", names.NameOf(ip.Address), ip.Address.ToString(), ip.Port),
            AllowResolve = resolve == null ? null : host => resolve(host),
            AllowCommand = exec == null ? null : c => exec(c.Path, c.Args),
        }, names);
    }

    // ---- env / wasmify imports -------------------------------------------------

    int PythonModule.IEnv.__cxa_allocate_exception(PythonModule m, int p0) => m.wasm_alloc(p0 == 0 ? 64 : p0);
    void PythonModule.IEnv.__cxa_throw(PythonModule m, int p0, int p1, int p2) => throw new WasmTrap("C++ exception thrown");
    int PythonModule.IEnv.getpid(PythonModule m) => 0;
    int PythonModule.IEnv.dlopen(PythonModule m, int p0, int p1) => 0;
    int PythonModule.IEnv.dlerror(PythonModule m) => 0;
    int PythonModule.IEnv.dlsym(PythonModule m, int p0, int p1) => 0;

    /// <summary>
    /// A call of a host function by Python code. The gate is released while the handler runs, so
    /// that it can enter the instance again; the guest waits here meanwhile.
    /// </summary>
    long PythonModule.IWasmify.callback_invoke(PythonModule m, int callbackId, int methodId, int reqPtr, int reqLen)
    {
        var handler = UserHandler;
        if (callbackId != CallbackId || handler == null) return 0;
        byte[] req = reqLen > 0 ? _mem.Slice((uint)reqPtr, reqLen).ToArray() : [];
        byte[] resp;
        _gate.Release();
        try
        {
            resp = handler(methodId, req);
        }
        finally
        {
            _gate.Wait();
        }
        // A nested call in which the interpreter ended itself: unwind this call too.
        if (_fault is { } fault) throw new PythonHostException("python: the interpreter ended during a nested call", fault);
        if (resp.Length == 0) return 0;
        int p = m.wasm_alloc(resp.Length);
        if (p == 0) throw new WasmTrap("out of guest memory for a host function's result");
        resp.CopyTo(_mem.Slice((uint)p, resp.Length));
        return (long)((ulong)(uint)p << 32 | (uint)resp.Length);
    }

    // ---- transport -------------------------------------------------------------

    private long CallExport(int mid, int p, int n) => mid switch
    {
        0 => _m.w_0_0(p, n), 1 => _m.w_0_1(p, n), 2 => _m.w_0_2(p, n), 3 => _m.w_0_3(p, n), 4 => _m.w_0_4(p, n),
        5 => _m.w_0_5(p, n), 6 => _m.w_0_6(p, n), 7 => _m.w_0_7(p, n), 8 => _m.w_0_8(p, n), 9 => _m.w_0_9(p, n),
        10 => _m.w_0_10(p, n), 11 => _m.w_0_11(p, n), 12 => _m.w_0_12(p, n), 13 => _m.w_0_13(p, n), 14 => _m.w_0_14(p, n),
        15 => _m.w_0_15(p, n), 16 => _m.w_0_16(p, n), 17 => _m.w_0_17(p, n), 18 => _m.w_0_18(p, n), 19 => _m.w_0_19(p, n),
        20 => _m.w_0_20(p, n), 21 => _m.w_0_21(p, n), 22 => _m.w_0_22(p, n), 23 => _m.w_0_23(p, n), 24 => _m.w_0_24(p, n),
        25 => _m.w_0_25(p, n), 26 => _m.w_0_26(p, n), 27 => _m.w_0_27(p, n), 28 => _m.w_0_28(p, n), 29 => _m.w_0_29(p, n),
        30 => _m.w_0_30(p, n), 31 => _m.w_0_31(p, n), 32 => _m.w_0_32(p, n), 33 => _m.w_0_33(p, n), 34 => _m.w_0_34(p, n),
        _ => throw new ArgumentOutOfRangeException(nameof(mid)),
    };

    private byte[] Invoke(int mid, ByteBuilder req) => Invoke(mid, req, CancellationToken.None, out _);

    /// <summary>
    /// Copies the request into guest memory, runs the export and returns a copy of its response.
    /// With a token that can be canceled, the call runs under the cancellation watchdog;
    /// <paramref name="interrupted"/> reports whether it fired. The guest runs on a thread with
    /// the instance's stack size.
    /// </summary>
    private byte[] Invoke(int mid, ByteBuilder req, CancellationToken ct, out bool interrupted)
    {
        var call = new GuestStack.Call { Mid = mid, Request = req, CancellationToken = ct };
        GuestStack.Run(_stackBytes, this, ref call);
        interrupted = call.Interrupted;
        return call.Response!;
    }

    void GuestStack.IWork.Run(ref GuestStack.Call call)
    {
        if (call.Action is { } action)
        {
            action();
            return;
        }
        _gate.Wait(call.CancellationToken);
        try
        {
            if (_fault is { } fault) throw Faulted(fault);
            if (_finalized) throw new ObjectDisposedException(nameof(Python));
            _depth++;
            try
            {
                call.Response = InvokeLocked(call.Mid, call.Request!.Span, call.CancellationToken, out call.Interrupted);
            }
            finally
            {
                if (--_depth == 0 && Closed) FinalizeLocked();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private byte[] InvokeLocked(int mid, ReadOnlySpan<byte> req, CancellationToken ct, out bool interrupted)
    {
        interrupted = false;
        // The module's mutable globals (the C stack pointer) as they are before the call: a trap
        // abandons the guest's frames, and the stack they held is given back by restoring them.
        ulong[] globals = _m.SaveGlobals();
        InterruptState? armed = null;
        try
        {
            int reqPtr = 0;
            if (req.Length > 0)
            {
                reqPtr = _m.wasm_alloc(req.Length);
                if (reqPtr == 0) throw new InsufficientMemoryException("python: out of guest memory for a request");
                req.CopyTo(_mem.Slice((uint)reqPtr, req.Length));
            }
            long packed;
            if (ct.CanBeCanceled) armed = Arm(ct);
            try
            {
                packed = CallExport(mid, reqPtr, req.Length);
            }
            finally
            {
                if (armed != null) interrupted = Disarm(armed);
            }
            if (reqPtr != 0) _m.wasm_free(reqPtr);
            uint respPtr = (uint)((ulong)packed >> 32), respLen = (uint)packed;
            if (respLen == 0) return [];
            byte[] resp = _mem.Slice(respPtr, checked((int)respLen)).ToArray();
            _m.wasm_free((int)respPtr);
            return resp;
        }
        catch (InsufficientMemoryException e)
        {
            throw new PythonHostException(e.Message);
        }
        catch (Exception e)
        {
            // Anything else that leaves the guest is a trap, or the guest ending itself. A trap
            // abandons the guest's frames; with the globals restored the stack they held is
            // given back and the instance goes on, as go-python's does. An interpreter that
            // ended itself (exit, a signal) is not used again.
            _m.RestoreGlobals(globals);
            if (e is WasiExitException or WasiSignalException) _fault ??= e;
            throw e switch
            {
                PythonHostException => e,
                WasiExitException x => new PythonExitException(x.ExitCode, e),
                WasiSignalException s => new PythonHostException($"python: the interpreter was terminated by signal {s.Signal}", e),
                _ => new PythonHostException("python: wasm trap: " + (WasmTrap.From(e)?.Message ?? e.Message), e),
            };
        }
    }

    private static PythonHostException Faulted(Exception fault) =>
        new("python: the interpreter has ended and the instance cannot be used: " + fault.Message, fault);

    private uint AddressOp(int mid)
    {
        var req = new ByteBuilder();
        req.PbUInt64(1, _h);
        return (uint)Pb.UInt64(Checked(Invoke(mid, req)), 1);
    }

    private static byte[] Checked(byte[] resp) =>
        Pb.Error(resp) is { } e ? throw new PythonHostException("python: " + e) : resp;

    /// <summary>
    /// Sends one bridge operation and returns its result envelope. <paramref name="interrupted"/>
    /// reports whether the cancellation watchdog fired while the guest ran: a raised envelope
    /// then means the interruption, not an exception of the code's own.
    /// </summary>
    public byte[] ValueOp(int mid, ByteBuilder req, CancellationToken ct, out bool interrupted)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Closed, typeof(Python));
        DrainReleases();
        return Pb.Bytes(Checked(Invoke(mid, req, ct, out interrupted)), 1);
    }

    // ---- handle releases ---------------------------------------------------------

    /// <summary>Records a handle whose host wrapper is gone. Safe from any thread, the finalizer thread included: it only appends to a list.</summary>
    public void QueueRelease(ulong id)
    {
        lock (_relLock) _pendingRel.Add(id);
    }

    /// <summary>Releases every queued handle in one guest call.</summary>
    private void DrainReleases()
    {
        List<ulong> ids;
        lock (_relLock)
        {
            if (_pendingRel.Count == 0) return;
            ids = _pendingRel;
            _pendingRel = [];
        }
        if (Closed) return;
        var packed = new ByteBuilder(ids.Count * 8);
        foreach (ulong id in ids) packed.U64(id);
        var req = new ByteBuilder(packed.Length + 16);
        req.PbUInt64(1, _h);
        req.PbBuffer(2, packed.Span);
        Invoke(MidRelease, req);
    }

    // ---- host functions ------------------------------------------------------------

    /// <summary>Tells the guest the callback id its calls of host functions go to. Runs once per instance.</summary>
    public void EnsureDispatcher()
    {
        lock (_dispatcherLock)
        {
            if (_dispatcherSet) return;
            ObjectDisposedException.ThrowIf(Closed, typeof(Python));
            var req = new ByteBuilder();
            req.PbUInt64(1, _h);
            req.PbInt32(2, CallbackId);
            Checked(Invoke(MidSetHostDispatcher, req));
            _dispatcherSet = true;
        }
    }

    // ---- cancellation ----------------------------------------------------------------

    private sealed class InterruptState(Instance owner)
    {
        public volatile bool Fired;
        public CancellationTokenRegistration Registration;

        public void Fire()
        {
            Fired = true;
            owner.SetBreakerBit();
        }
    }

    /// <summary>
    /// Stages the pending asynchronous exception (the KeyboardInterrupt class in the thread
    /// state's async_exc slot) before the guest call starts, and registers the watchdog: when the
    /// token is canceled it sets the eval-breaker bit with one atomic store into linear memory,
    /// from the canceling thread, without a call into the busy instance. CPython tests the
    /// breaker on every backward jump and raises the staged exception.
    /// </summary>
    private InterruptState Arm(CancellationToken ct)
    {
        *(uint*)(_mem.Base + _asyncExcAddr) = _kbdInterruptObj;
        var state = new InterruptState(this);
        _armed.Add(state);
        state.Registration = ct.UnsafeRegister(static s => ((InterruptState)s!).Fire(), state);
        return state;
    }

    /// <summary>
    /// Ends a watchdog after its call returned, and reports whether it fired. The staging is
    /// cleared either way: the call may have finished before the guest took the interrupt, and a
    /// flag left behind would interrupt the next call. A call that is still running around this
    /// one (this one was made by a host function) keeps its own staging.
    /// </summary>
    private bool Disarm(InterruptState state)
    {
        // Waits for a callback that is running, so Fired is final afterwards.
        state.Registration.Dispose();
        _armed.Remove(state);
        bool fired = state.Fired;
        *(uint*)(_mem.Base + _asyncExcAddr) = _armed.Count > 0 ? _kbdInterruptObj : 0;
        if (fired) Interlocked.And(ref *(uint*)(_mem.Base + _breakerAddr), ~AsyncExceptionBit);
        foreach (var outer in _armed)
        {
            if (outer.Fired)
            {
                SetBreakerBit();
                break;
            }
        }
        return fired;
    }

    private void SetBreakerBit() => Interlocked.Or(ref *(uint*)(_mem.Base + _breakerAddr), AsyncExceptionBit);

    // ---- close ---------------------------------------------------------------------

    /// <summary>
    /// Closes the instance: every later operation fails, and outstanding handles become inert.
    /// The interpreter is finalized and its memory released at once, or, when a call is still in
    /// flight (Close was called by a host function, or from another thread), when that call returns.
    /// </summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        var close = new GuestStack.Call
        {
            Action = () =>
            {
                _gate.Wait();
                try
                {
                    if (_depth == 0) FinalizeLocked();
                }
                finally
                {
                    _gate.Release();
                }
            },
        };
        GuestStack.Run(_stackBytes, this, ref close);
    }

    private void FinalizeLocked()
    {
        if (_finalized) return;
        _finalized = true;
        try
        {
            if (_fault == null)
            {
                var req = new ByteBuilder();
                req.PbUInt64(1, _h);
                InvokeLocked(MidClose, req.Span, CancellationToken.None, out _);
            }
        }
        catch (Exception)
        {
            // The interpreter's finalization failed; its memory is released all the same.
        }
        finally
        {
            _wasi.Dispose();
            _mem.Dispose();
        }
    }
}
