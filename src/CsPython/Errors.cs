namespace CsPython;

/// <summary>
/// An uncaught Python exception, surfaced by <see cref="Python.Eval"/> (as
/// <see cref="PythonResult.Error"/>), <see cref="Python.RunFile"/>, calls and the value operations.
/// </summary>
public sealed class PythonError : Exception
{
    internal PythonError(string type, string pythonMessage, string traceback, ObjectValue? value)
        : base(pythonMessage.Length == 0 ? type : type + ": " + pythonMessage)
    {
        Type = type;
        PythonMessage = pythonMessage;
        Traceback = traceback;
        Value = value;
    }

    /// <summary>
    /// The exception type's name as Python prints it: <c>ValueError</c>,
    /// <c>json.decoder.JSONDecodeError</c>, <c>__main__.MyError</c>.
    /// </summary>
    public string Type { get; }

    /// <summary><c>str(exc)</c>. <see cref="Exception.Message"/> is the type and this text, as <c>Type: message</c>.</summary>
    public string PythonMessage { get; }

    /// <summary>
    /// The formatted traceback (<c>traceback.format_exception</c>), ending with the
    /// <c>Type: message</c> line: what the interpreter would have printed had the exception gone uncaught.
    /// </summary>
    public string Traceback { get; }

    /// <summary>
    /// The exception instance itself, live in the interpreter: its attributes (<c>args</c>,
    /// <c>__cause__</c>, ...) are reachable through the object protocol, and throwing this
    /// <see cref="PythonError"/> from a <see cref="HostFunction"/> re-raises this exact instance.
    /// Null when the failure was raised by the bridge and not by Python code (a stale handle, for example).
    /// </summary>
    public ObjectValue? Value { get; }
}

/// <summary>
/// An uncaught <c>SystemExit</c> (<c>sys.exit()</c>, <c>raise SystemExit</c>). The interpreter is
/// unwound cleanly and stays usable.
/// </summary>
public sealed class PythonExitException : Exception
{
    internal PythonExitException(int exitCode, Exception? inner = null)
        : base($"python: exit({exitCode})", inner) => ExitCode = exitCode;

    /// <summary>
    /// The exit status as CPython would report it to the shell: <c>None</c> is 0, an int is that
    /// int, anything else is 1 (after printing it to stderr).
    /// </summary>
    public int ExitCode { get; }
}

/// <summary>
/// A failure of the host side of the bridge, as opposed to a Python exception: a WebAssembly
/// trap, an interpreter that did not start, a malformed response. The instance goes on after a
/// trap; once the interpreter has ended itself (it exited, or a signal ended it) every later
/// call throws this exception.
/// </summary>
public class PythonHostException : Exception
{
    /// <summary>Makes the exception with a message.</summary>
    public PythonHostException(string message) : base(message) { }

    /// <summary>Makes the exception with a message and the exception that caused it.</summary>
    public PythonHostException(string message, Exception? inner) : base(message, inner) { }
}
