using Xunit;

namespace CsPython.Tests;

/// <summary>
/// A script cannot end the host by recursing: what CPython's own check does not stop (the limit
/// raised out of reach, or C code that recurses without a frame the check sees) ends the call
/// with a trap before the thread's stack is used up.
/// </summary>
public sealed class StackTests : PythonTestBase
{
    // A small stack, for the recursion to reach its end quickly.
    private static Python Small() => new(new PythonConfig { StackBytes = 32 << 20 });

    [Fact]
    public void TheDefaultLimitIsARecursionError()
    {
        using var p = Small();
        MustEval(p, "def f(n):\n    return f(n + 1)");
        Assert.StartsWith("RecursionError", PyTry(p, "f(0)"));
    }

    [Fact]
    public void ARecursionPastTheStackIsATrapNotTheEndOfTheHost()
    {
        using var p = Small();
        MustEval(p, "import sys\nsys.setrecursionlimit(10**9)\ndef f(n):\n    return f(n + 1)");
        // The frames fill the guest's memory first; releasing that many at once is what recurses.
        var e = Assert.Throws<PythonHostException>(() => p.Eval("f(0)"));
        Assert.Contains("call stack exhausted", e.Message);
        // The instance still answers, with the memory the abandoned call left it: a second
        // attempt ends in an exception of Python's, or in the same trap.
        Assert.Equal("2", EvalRepr(p, "1 + 1"));
        try
        {
            Assert.NotNull(p.Eval("f(0)").Error);
        }
        catch (PythonHostException again)
        {
            Assert.Contains("call stack exhausted", again.Message);
        }
        // And another instance is not touched by it.
        using var q = Small();
        MustEval(q, "def g(n):\n    return 0 if n == 0 else 1 + g(n - 1)");
        Assert.Equal("500", EvalRepr(q, "g(500)"));
    }

    /// <summary>A stack too small for a bound function to run at the end of a recursion is made the minimum.</summary>
    [Fact]
    public void ABoundFunctionRunsAtTheEndOfTheSmallestStack()
    {
        using var p = new Python(new PythonConfig { StackBytes = 64 << 10 });
        // A host function that needs half a megabyte of stack, called at the bottom of every recursion.
        static int Deep(int n)
        {
            Span<byte> pad = stackalloc byte[512];
            pad[0] = (byte)n;
            return n == 0 ? pad[0] : Deep(n - 1) + pad[n % 512];
        }
        p.Bind("deep", (_, _) => new IntValue(Deep(900)));
        MustEval(p, "import sys\nsys.setrecursionlimit(10**9)\nclass C:\n    def __getattr__(self, name):\n        deep()\n        return getattr(self, name + 'x')");
        try
        {
            Assert.NotNull(p.Eval("C().a").Error);
        }
        catch (PythonHostException e)
        {
            Assert.Contains("call stack exhausted", e.Message);
        }
        Assert.Equal("2", EvalRepr(p, "1 + 1"));
    }

    [Fact]
    public void ADeeplyNestedObjectDoesNotEndTheHost()
    {
        using var p = Small();
        // Releasing (or printing) two million nested lists recurses in C code, with no Python frame.
        MustEval(p, "import sys\nsys.setrecursionlimit(10**9)\nx = []\nfor i in range(2000000):\n    x = [x]");
        try
        {
            p.Eval("del x");
        }
        catch (PythonHostException e)
        {
            Assert.Contains("call stack exhausted", e.Message);
        }
        Assert.Equal("2", EvalRepr(p, "1 + 1"));
    }
}
