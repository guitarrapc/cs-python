using Wasm2Cs.Wasi;

namespace CsPython;

/// <summary>
/// Decides whether the guest may open an outbound connection. Called before each connect.
/// </summary>
/// <param name="network">The network: <c>tcp</c>.</param>
/// <param name="host">The host name the guest resolved to reach this address; empty when it connected to a literal address.</param>
/// <param name="ip">The address the connection would be made to.</param>
/// <param name="port">The port.</param>
/// <returns>False to refuse the connection.</returns>
public delegate bool DialPolicy(string network, string host, string ip, int port);

/// <summary>Decides whether the guest may resolve <paramref name="host"/>. Called before each lookup.</summary>
/// <returns>False to refuse the lookup.</returns>
public delegate bool ResolvePolicy(string host);

/// <summary>
/// Decides whether the guest may start a host process. Called before every spawn
/// (<c>subprocess.run</c>, <c>Popen</c>) with the executable path and the full argument list.
/// </summary>
/// <returns>False to refuse the spawn (the guest sees a <c>PermissionError</c>).</returns>
public delegate bool ExecPolicy(string path, IReadOnlyList<string> argv);

/// <summary>
/// Configures the sandbox of a new <see cref="Python"/> instance. The default configuration is a
/// usable, fully sandboxed interpreter: a private in-memory file system pre-loaded with the
/// embedded standard library, an empty environment, standard streams that are not the host's,
/// and every capability refused: no outbound connections, no name resolution, no process spawns.
/// Each capability is granted by setting its property.
/// </summary>
public sealed class PythonConfig
{
    /// <summary>
    /// The path inside the instance's file system (<see cref="FileSystem"/>) that holds the Python
    /// standard library (the <c>Lib/</c> tree); it becomes the sole module search path. Null or
    /// empty is <c>/</c>, which is right for the default file system and for
    /// <see cref="PythonFileSystem.NewStdlibMemory"/>. An instance on the host file system
    /// (<see cref="PythonFileSystem.Host"/>) either mounts the library from memory
    /// (<see cref="StdlibFileSystem"/>) or points this at a host directory, such as the one
    /// <see cref="PythonFileSystem.ExtractStdlib"/> returns.
    /// </summary>
    public string? StdlibDir { get; init; }

    /// <summary>
    /// A file system that holds the standard library at its root, mounted in the instance at
    /// <see cref="StdlibDir"/> (an absolute path, which need not exist in <see cref="FileSystem"/>
    /// and hides what is there if it does). With <see cref="PythonFileSystem.Host"/> and
    /// <see cref="PythonFileSystem.NewStdlibMemory"/> here, an instance on the host's file system
    /// reads the library from memory, and nothing is written to the host for it:
    /// <see cref="PythonFileSystem.StdlibMount"/> is a path for it. Null mounts nothing.
    /// </summary>
    public IWasiFileSystem? StdlibFileSystem { get; init; }

    /// <summary>
    /// The environment the guest sees (<c>os.environ</c>), as <c>NAME=value</c> strings. Null is an
    /// empty environment: the host process's environment is not passed on.
    /// </summary>
    public IReadOnlyList<string>? Env { get; init; }

    /// <summary>
    /// The outbound-connection policy. Null, the default, refuses every connection. A connection
    /// to a host name needs both <see cref="Resolve"/> and this; one to a literal address needs
    /// only this. The connection is made to the address the policy approved.
    /// </summary>
    public DialPolicy? Dial { get; init; }

    /// <summary>The name-resolution policy. Null, the default, refuses every lookup.</summary>
    public ResolvePolicy? Resolve { get; init; }

    /// <summary>
    /// The process-spawn policy. A spawn runs a program of the host, so a sandbox that allows any
    /// should allow a strict list. Null, the default, refuses every spawn.
    /// </summary>
    public ExecPolicy? Exec { get; init; }

    /// <summary>What the guest reads from fd 0 (<c>sys.stdin</c>, <c>input()</c>). Null is an empty stream; the host process's stdin is not used.</summary>
    public Stream? Stdin { get; init; }

    /// <summary>
    /// Where the guest's writes to fd 1 go. Null discards them. <c>print()</c> output during
    /// <see cref="Python.Eval"/> is captured into <see cref="PythonResult.Stdout"/> instead; this is
    /// the stream <see cref="Python.RunFile"/> and code run through calls write to.
    /// </summary>
    public Stream? Stdout { get; init; }

    /// <summary>Where the guest's writes to fd 2 go. Null discards them.</summary>
    public Stream? Stderr { get; init; }

    /// <summary>
    /// When greater than 0, the cap of the instance's WebAssembly linear memory, rounded down to a
    /// multiple of the 64 KiB page size. An allocation that would grow the memory past it fails
    /// in the guest (Python raises <c>MemoryError</c>) instead of growing the host process. A cap
    /// below the interpreter's initial memory leaves it no room to grow, and the instance does
    /// not start.
    /// </summary>
    public long MaxMemoryBytes { get; init; }

    /// <summary>
    /// The size of the host stack the interpreter's code runs on; 0, the default, is 256 MiB. The
    /// interpreter's C code keeps its call frames on the host's stack, so every call into an
    /// instance runs on a pooled thread with a stack of this size (the space is reserved, and
    /// used only as far as the code recurses). Deeply recursive code needs it. When the stack
    /// runs out before CPython's own recursion check raises <c>RecursionError</c> (a script that
    /// raised <c>sys.setrecursionlimit</c> out of reach does that), the call ends with a
    /// <see cref="PythonHostException"/>, "call stack exhausted": the host's process is not ended. The instance still answers, but
    /// what the abandoned call held is not released (often most of its memory), so dispose it. A smaller stack reaches that point sooner (a recursion that
    /// fills the default takes several seconds to unwind).
    /// A stack smaller than 8 MiB is made 8 MiB: the functions bound into Python run in the
    /// last eighth of it.
    /// </summary>
    public long StackBytes { get; init; }

    /// <summary>
    /// The file system the instance sees as its whole guest file system (<c>/</c>). Giving two
    /// instances separate file systems isolates them completely. <see cref="PythonFileSystem"/>
    /// makes the usual ones: in memory, a directory of the host, or the whole host file system;
    /// any other <see cref="IWasiFileSystem"/> works the same way. Null, the default, is a private
    /// in-memory file system pre-loaded with the standard library
    /// (<see cref="PythonFileSystem.NewStdlibMemory"/>), so that an embedding touches the host's
    /// disk only when asked to.
    /// </summary>
    public IWasiFileSystem? FileSystem { get; init; }
}
