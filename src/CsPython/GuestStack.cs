using System.Runtime.ExceptionServices;

namespace CsPython;

/// <summary>
/// Runs the interpreter's code on threads with a large stack. Translated WebAssembly keeps its
/// call frames on the host thread's stack, and C code recurses deeply (a nested data structure's
/// repr, a parser, mutually recursive Python and C calls): on a thread of the default size the
/// host stack runs out, which ends a .NET process, long before CPython's own recursion guard
/// (which watches the guest's C stack) raises RecursionError. A call that is already on such a
/// thread (a host function calling back into an instance) runs in place.
/// </summary>
internal static class GuestStack
{
    /// <summary>The stack a worker gets when the configuration names none.</summary>
    public const int DefaultBytes = 256 << 20;

    /// <summary>
    /// The smallest stack: the interpreter's stack checks stop a recursion one eighth of the stack
    /// before its end, and a C# function bound into Python, with the .NET runtime under it, runs
    /// in what is left. 8 MiB leaves it 1 MiB, the stack an ordinary .NET thread has.
    /// </summary>
    public const int MinBytes = 8 << 20;

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    [ThreadStatic] private static Worker? t_worker;

    private static readonly Lock s_lock = new();
    private static readonly Dictionary<int, Stack<Worker>> s_idle = [];

    /// <summary>One unit of work for a worker; implemented by the instance, so that a call allocates nothing for the hop.</summary>
    internal interface IWork
    {
        void Run(ref Call call);
    }

    /// <summary>The arguments and results of one call of an instance.</summary>
    internal struct Call
    {
        public int Mid;
        public ByteBuilder? Request;
        public CancellationToken CancellationToken;
        public byte[]? Response;
        public bool Interrupted;
        public Action? Action;
    }

    private sealed class Worker
    {
        private readonly int _stackBytes;
        private readonly ManualResetEventSlim _start = new(false), _done = new(false);
        private IWork? _work;
        private ExecutionContext? _context;
        private ExceptionDispatchInfo? _error;
        public Call Call;

        public Worker(int stackBytes)
        {
            _stackBytes = stackBytes;
            new Thread(Loop, stackBytes) { IsBackground = true, Name = "CsPython interpreter" }.Start();
        }

        public int StackBytes => _stackBytes;

        public void Run(IWork work)
        {
            _work = work;
            _context = ExecutionContext.Capture();
            _start.Set();
            _done.Wait();
            _done.Reset();
            _work = null;
            _context = null;
            var error = _error;
            _error = null;
            error?.Throw();
        }

        private static readonly ContextCallback s_run = static s => ((Worker)s!).RunWork();

        private void RunWork() => _work!.Run(ref Call);

        private void Loop()
        {
            t_worker = this;
            while (true)
            {
                if (!_start.Wait(IdleTimeout))
                {
                    if (Retire(this)) return;
                    _start.Wait(); // a caller took this worker just before it could retire
                }
                _start.Reset();
                try
                {
                    // The caller's execution context (AsyncLocal values, culture) is what a host
                    // function the guest calls sees.
                    if (_context is { } ec) ExecutionContext.Run(ec, s_run, this);
                    else RunWork();
                }
                catch (Exception e)
                {
                    _error = ExceptionDispatchInfo.Capture(e);
                }
                _done.Set();
            }
        }
    }

    private static Worker Rent(int stackBytes)
    {
        lock (s_lock)
        {
            if (s_idle.TryGetValue(stackBytes, out var idle) && idle.Count > 0) return idle.Pop();
        }
        return new Worker(stackBytes);
    }

    private static void Return(Worker w)
    {
        lock (s_lock)
        {
            if (!s_idle.TryGetValue(w.StackBytes, out var idle)) s_idle[w.StackBytes] = idle = new Stack<Worker>();
            idle.Push(w);
        }
    }

    /// <summary>Takes an idle worker out of the pool for good; false when a caller has rented it meanwhile.</summary>
    private static bool Retire(Worker w)
    {
        lock (s_lock)
        {
            if (!s_idle.TryGetValue(w.StackBytes, out var idle) || !idle.Contains(w)) return false;
            var keep = idle.Where(x => !ReferenceEquals(x, w)).Reverse().ToArray();
            idle.Clear();
            foreach (var x in keep) idle.Push(x);
            return true;
        }
    }

    /// <summary>The stack size a configuration asks for, as a thread takes it.</summary>
    public static int Normalize(long configured)
    {
        if (configured <= 0) return DefaultBytes;
        return (int)Math.Clamp(configured, MinBytes, int.MaxValue & ~0xFFFF);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with <paramref name="call"/> on a thread with a stack of
    /// <paramref name="stackBytes"/>: in place when the calling thread is one, on a pooled worker
    /// otherwise, waiting for it. An exception of the work is thrown to the caller as it was.
    /// </summary>
    public static void Run(int stackBytes, IWork work, ref Call call)
    {
        if (t_worker != null)
        {
            work.Run(ref call);
            return;
        }
        var w = Rent(stackBytes);
        w.Call = call;
        try
        {
            w.Run(work);
        }
        finally
        {
            call = w.Call;
            w.Call = default;
            Return(w);
        }
    }
}
