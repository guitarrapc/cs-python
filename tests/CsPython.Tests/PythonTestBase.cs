using Xunit;

namespace CsPython.Tests;

/// <summary>A fact that needs the Unix programs the subprocess tests start (<c>/bin/echo</c>, <c>/bin/sh</c>).</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (!File.Exists("/bin/echo") || !File.Exists("/bin/sh")) Skip = "needs /bin/echo and /bin/sh";
    }
}

/// <summary>Makes instances that are disposed with the test, and the helpers the suites share.</summary>
public abstract class PythonTestBase : IDisposable
{
    private readonly List<Python> _instances = [];

    protected Python NewPy(PythonConfig? config = null)
    {
        var p = new Python(config ?? new PythonConfig());
        lock (_instances) _instances.Add(p);
        return p;
    }

    public void Dispose()
    {
        lock (_instances)
        {
            foreach (var p in _instances) p.Dispose();
        }
        Cleanup();
        GC.SuppressFinalize(this);
    }

    /// <summary>What a test class removes after its instances are disposed.</summary>
    protected virtual void Cleanup() { }

    /// <summary>Evaluates, failing on a Python exception.</summary>
    protected static PythonResult MustEval(Python p, string src)
    {
        var r = p.Eval(src);
        Assert.True(r.Error is null, $"Eval({src}) python error: {r.Error}");
        return r;
    }

    /// <summary>The repr() of the expression's value.</summary>
    protected static string EvalRepr(Python p, string expr) => MustEval(p, "repr(" + expr + ")").Value.As<StrValue>().Value;

    protected static T EvalAs<T>(Python p, string expr) where T : Value => MustEval(p, expr).Value.As<T>();

    protected static long Int64Of(Value v) => v.As<IntValue>().ToInt64();

    protected static string StrOf(Value v) => v.As<StrValue>().Value;

    protected static ModuleValue MainModule(Python p) => p.Import("__main__");

    /// <summary>
    /// Runs code that is expected to raise and returns the exception text ("Type: message"). The
    /// code is wrapped in try/except, so it may have several statements.
    /// </summary>
    protected static string PyTry(Python p, string src)
    {
        string indented = "    " + src.Replace("\n", "\n    ");
        var r = MustEval(p, "try:\n" + indented + "\nexcept Exception as e:\n    print(f'{type(e).__name__}: {e}')");
        return r.Stdout.Trim();
    }
}
