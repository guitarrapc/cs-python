using System.Numerics;
using System.Runtime.CompilerServices;
using Xunit;

namespace CsPython.Tests;

/// <summary>
/// The host and Python sides of the bridge: typed values crossing in both directions,
/// identity-preserving object handles, the container and object protocols, calling Python
/// (positional and keyword arguments), exposing host functions to Python, error propagation both
/// ways, re-entrancy, handle lifetime, and cancellation of a call.
/// </summary>
public class BridgeTests : PythonTestBase
{
    private static string MustRepr(Value v) => v.As<ObjectValue>().Repr();

    [Fact]
    public void CallWithArgsAndKwargs()
    {
        var p = NewPy();
        MustEval(p, "def f(a, b=2, *, c=3):\n    return (a, b, c)");
        var f = EvalAs<FunctionValue>(p, "f");
        Assert.Equal("function", f.TypeName);
        Assert.True(f.Callable);

        var tup = f.Call(1, new Kwarg("c", 30)).As<TupleValue>();
        var vals = tup.Values();
        Assert.Equal([1L, 2L, 30L], vals.Select(Int64Of));
        Assert.Equal(3, tup.Len());

        // CallMethod on the module: __main__.f(10, 20).
        Assert.Equal("(10, 20, 3)", MustRepr(MainModule(p).CallMethod("f", 10, 20)));

        // A wrong call raises TypeError.
        Assert.Equal("TypeError", Assert.Throws<PythonError>(() => f.Call()).Type);
    }

    [Fact]
    public void ValueKindsAcrossBridge()
    {
        var p = NewPy();

        // Python to the host.
        Assert.Equal(Kind.None, EvalAs<NoneValue>(p, "None").Kind);
        Assert.True(EvalAs<BoolValue>(p, "True").Value);
        Assert.Equal(-42, EvalAs<IntValue>(p, "-42").ToInt64());
        Assert.Equal(1.5, EvalAs<FloatValue>(p, "1.5").Value);
        Assert.True(double.IsNaN(EvalAs<FloatValue>(p, "float('nan')").Value));
        Assert.Equal(new Complex(1, 2), EvalAs<ComplexValue>(p, "1+2j").Value);
        Assert.Equal("héllo", EvalAs<StrValue>(p, "'héllo'").Value);
        Assert.Equal(new byte[] { 0x00, 0xff }, EvalAs<BytesValue>(p, "b'\\x00\\xff'").ToArray());

        // The host to Python: the type name and equality as Python sees them.
        MustEval(p, "def tn(x):\n    return type(x).__name__\ndef same(x, y):\n    return x == y and type(x) is type(y)");
        var m = MainModule(p);
        (Value? V, string Name, string Expr)[] cases =
        [
            (Value.None, "NoneType", "None"),
            (Value.Of(true), "bool", "True"),
            (Value.Of(7), "int", "7"),
            ((sbyte)-3, "int", "-3"),
            (Value.Of(ulong.MaxValue), "int", "2**64 - 1"),
            (Value.Of(2.25), "float", "2.25"),
            (Value.Of(0.5f), "float", "0.5"),
            (Value.Of(new Complex(3, -4)), "complex", "3-4j"),
            (Value.Of("wasm"), "str", "'wasm'"),
            (Value.Of("raw\0"u8), "bytes", "b'raw\\x00'"),
            (Value.Of(BigInteger.One << 100), "int", "2**100"),
            (null, "NoneType", "None"),
        ];
        foreach (var (v, name, expr) in cases)
        {
            Assert.Equal(name, StrOf(m.CallMethod("tn", v)));
            Assert.True(m.CallMethod("same", v, EvalAs<Value>(p, expr)).As<BoolValue>().Value, $"{v} != {expr} in Python");
        }
    }

    [Fact]
    public void BigIntRoundTrip()
    {
        var p = NewPy();
        foreach (string expr in (string[])["2**100", "-(2**100)", "2**63", "-(2**63) - 1", "10**40 + 7"])
        {
            var v = EvalAs<IntValue>(p, expr);
            Assert.True(v.IsBig, expr);
            Assert.False(v.TryGetInt64(out _));
            Assert.Throws<OverflowException>(() => v.ToInt64());
            Assert.Equal(EvalAs<StrValue>(p, "str(" + expr + ")").Value, v.ToBigInteger().ToString());
            // Back into Python: equal to the original.
            var eq = EvalAs<FunctionValue>(p, "lambda x: x == " + expr);
            Assert.True(eq.Call(v).As<BoolValue>().Value, expr);
        }
        // The boundary values stay small ints.
        Assert.False(EvalAs<IntValue>(p, "2**63 - 1").IsBig);
        Assert.Equal(long.MinValue, EvalAs<IntValue>(p, "-(2**63)").ToInt64());
    }

    [Fact]
    public void StrSurrogateRoundTrip()
    {
        var p = NewPy();
        string s = EvalAs<StrValue>(p, "'a\\ud800b'").Value;
        Assert.Equal(3, s.Length);
        Assert.Equal('\ud800', s[1]);
        MustEval(p, "def check(s):\n    return s == 'a\\ud800b' and len(s) == 3");
        Assert.True(MainModule(p).CallMethod("check", s).As<BoolValue>().Value);
        // Text outside the basic plane is a surrogate pair on the host and one code point in Python.
        MustEval(p, "def check2(s):\n    return s == '\\U0001F600!' and len(s) == 2");
        Assert.True(MainModule(p).CallMethod("check2", "\U0001F600!").As<BoolValue>().Value);
        Assert.Equal("\U0001F600!", EvalAs<StrValue>(p, "'\\U0001F600!'").Value);
    }

    [Fact]
    public void ObjectIdentityRoundTrip()
    {
        var p = NewPy();
        MustEval(p, "class Counter:\n    def __init__(self):\n        self.n = 0\n    def inc(self):\n        self.n += 1\n        return self.n\nc = Counter()");

        var c1 = EvalAs<ObjectValue>(p, "c");
        var c2 = EvalAs<ObjectValue>(p, "c");
        Assert.NotSame(c1, c2);
        Assert.Equal(c1, c2);
        Assert.Equal(c1.GetHashCode(), c2.GetHashCode());
        Assert.Equal("__main__.Counter", c1.TypeName);
        Assert.False(c1.Callable);
        c1.CallMethod("inc");
        Assert.Equal(1, EvalAs<IntValue>(p, "c.n").ToInt64());
        c1.SetAttr("n", 41);
        Assert.Equal(42, Int64Of(MustEval(p, "c.inc()").Value));
        Assert.Equal(42, Int64Of(c2.Attr("n")));

        // The class is a ClassValue; calling it makes an instance.
        var cls = EvalAs<ClassValue>(p, "Counter");
        Assert.Equal("type", cls.TypeName);
        Assert.True(cls.Callable);
        var inst = cls.Call().As<ObjectValue>();
        Assert.True(inst.IsInstance(cls));
        Assert.NotEqual(c1, inst);
        // A handle passed back gives Python the same object.
        MustEval(p, "def is_c(x):\n    return x is c");
        Assert.True(MainModule(p).CallMethod("is_c", c1).As<BoolValue>().Value);
        // A handle of another instance is refused.
        var other = NewPy();
        var foreign = EvalAs<ObjectValue>(other, "object()");
        var e = Assert.Throws<ArgumentException>(() => MainModule(p).CallMethod("is_c", foreign));
        Assert.Contains("different Python instance", e.Message);
        Assert.Throws<ArgumentException>(() => inst.IsInstance(EvalAs<ClassValue>(other, "object")));
    }

    [Fact]
    public void ContainerOperations()
    {
        var p = NewPy();

        var lst = p.NewList(1, "two");
        Assert.Equal(Kind.List, lst.Kind);
        Assert.Equal("list", lst.TypeName);
        lst.Append(3.0, Value.None);
        Assert.Equal(4, lst.Len());
        lst.SetIndex(0, 100);
        Assert.Equal(100, Int64Of(lst.Index(0)));
        Assert.Equal(Kind.None, lst.Index(-1).Kind);
        Assert.Equal("IndexError", Assert.Throws<PythonError>(() => lst.Index(99)).Type);
        var vals = lst.Values();
        Assert.Equal(4, vals.Count);
        Assert.Equal("two", StrOf(vals[1]));
        Assert.True(lst.Contains("two"));
        lst.DelItem(1);
        Assert.Equal(3, lst.Len());

        var tup = p.NewTuple("a", lst);
        Assert.Equal(Kind.Tuple, tup.Kind);
        Assert.Equal(lst, tup.Index(1));

        var d = p.NewDict(new DictItem("k", 1), new DictItem(2, lst));
        Assert.Equal(Kind.Dict, d.Kind);
        Assert.True(d.TryGet("k", out var got));
        Assert.Equal(1, Int64Of(got));
        Assert.False(d.TryGet("missing", out got));
        Assert.Equal(Kind.None, got.Kind);
        d.Set("k", "v");
        var keys = d.Keys();
        Assert.Equal(2, keys.Count);
        Assert.Equal("k", StrOf(keys[0]));
        var dvals = d.Values();
        Assert.Equal(2, dvals.Count);
        Assert.Equal("v", StrOf(dvals[0]));
        var items = d.Items();
        Assert.Equal(2, items.Count);
        Assert.Equal(2, Int64Of(items[1].Key!));
        Assert.Equal(lst, items[1].Value);
        d.Delete(2);
        Assert.Equal(1, d.Len());
        Assert.Equal("KeyError", Assert.Throws<PythonError>(() => d.Delete("nope")).Type);
        // The dict is the same object Python sees.
        MainModule(p).SetAttr("d", d);
        Assert.Equal("{'k': 'v'}", EvalRepr(p, "d"));

        var s = p.NewSet(1, 1, 2);
        Assert.Equal(Kind.Set, s.Kind);
        Assert.Equal(2, s.Len());
        s.Add(3);
        s.Discard(1);
        s.Discard(99);
        Assert.True(s.Contains(3));
        Assert.Equal(2, s.Values().Count);
        var fs = p.NewFrozenSet("x");
        Assert.Equal(Kind.FrozenSet, fs.Kind);
        Assert.Equal("frozenset", fs.TypeName);
        Assert.True(fs.Contains("x"));
        Assert.Single(fs.Values());
        // A lookup by a str key through the generic protocol.
        Assert.Equal("v", StrOf(d.Item("k")));
        // Empty aggregates.
        Assert.Equal(0, p.NewList().Len());
        Assert.Equal(0, p.NewDict().Len());
    }

    [Fact]
    public void SubclassesCrossAsHandles()
    {
        var p = NewPy();
        MustEval(p, "import enum, collections\nclass Color(enum.IntEnum):\n    RED = 1\nclass S(str):\n    pass\nPoint = collections.namedtuple('Point', 'x y')");

        var red = EvalAs<Value>(p, "Color.RED");
        var o = Assert.IsType<ObjectValue>(red);
        Assert.Equal("__main__.Color", o.TypeName);
        Assert.Equal(1, Int64Of(o.Attr("value")));
        Assert.IsNotType<StrValue>(EvalAs<Value>(p, "S('x')"));
        Assert.Equal("collections.OrderedDict", EvalAs<DictValue>(p, "collections.OrderedDict(a=1)").TypeName);
        var pt = EvalAs<TupleValue>(p, "Point(1, 2)");
        Assert.Equal("__main__.Point", pt.TypeName);
        Assert.Equal(2, Int64Of(pt.Attr("y")));
        // The other handle kinds.
        Assert.Equal("module", EvalAs<ModuleValue>(p, "enum").TypeName);
        Assert.Equal("builtin_function_or_method", EvalAs<FunctionValue>(p, "len").TypeName);
        Assert.Equal(Kind.Function, EvalAs<FunctionValue>(p, "[].append").Kind);
        Assert.Equal(Kind.Object, EvalAs<Value>(p, "(x for x in range(3))").Kind);
        Assert.Equal(Kind.Object, EvalAs<Value>(p, "bytearray(b'x')").Kind);
    }

    [Fact]
    public void ImportAndModuleProtocol()
    {
        var p = NewPy();
        var js = p.Import("json");
        Assert.Equal(Kind.Module, js.Kind);
        Assert.Equal("module", js.TypeName);
        var d = p.NewDict(new DictItem("a", 1));
        Assert.Equal("{\"a\": 1}", StrOf(js.CallMethod("dumps", d, new Kwarg("sort_keys", true))));
        Assert.StartsWith("<module 'json'", js.Str());
        Assert.Equal("ModuleNotFoundError", Assert.Throws<PythonError>(() => p.Import("no_such_module_xyz")).Type);
        // A dotted import returns the leaf module.
        Assert.EndsWith("path", StrOf(p.Import("os.path").Attr("__name__")));
    }

    [Fact]
    public void CallRaisesPythonError()
    {
        var p = NewPy();
        MustEval(p, "def boom():\n    raise KeyError('k')");
        var pe = Assert.Throws<PythonError>(() => MainModule(p).CallMethod("boom"));
        Assert.Equal("KeyError", pe.Type);
        Assert.Equal("'k'", pe.PythonMessage);
        Assert.NotNull(pe.Value);
        Assert.Contains("in boom", pe.Traceback);
        // Attribute failures too.
        Assert.Equal("AttributeError", Assert.Throws<PythonError>(() => pe.Value.Attr("nope")).Type);
        // SystemExit raised by a call is the exit exception.
        MustEval(p, "def leave():\n    raise SystemExit(4)");
        Assert.Equal(4, Assert.Throws<PythonExitException>(() => MainModule(p).CallMethod("leave")).ExitCode);
        Assert.Equal("2", EvalRepr(p, "1+1"));
    }

    [Fact]
    public void NewFunctionAndBind()
    {
        var p = NewPy();

        p.Bind("host_upper", (args, _) => args[0].As<StrValue>().Value.ToUpperInvariant());
        Assert.Equal("HELLO", EvalAs<StrValue>(p, "host_upper(\"hello\")").Value);

        // Keyword arguments, and the default when one is absent.
        p.Bind("host_join", (args, kwargs) =>
        {
            string sep = kwargs.TryGetValue("sep", out var v) ? StrOf(v) : ",";
            return string.Join(sep, args.Select(Int64Of));
        });
        Assert.Equal("1-2-3", EvalAs<StrValue>(p, "host_join(1, 2, 3, sep='-')").Value);
        Assert.Equal("4,5", EvalAs<StrValue>(p, "host_join(4, 5)").Value);
        p.Bind("host_none", (_, _) => null);
        Assert.Equal(Kind.None, EvalAs<Value>(p, "host_none()").Kind);

        // NewFunction: a first-class value with the given __name__, usable as an argument
        // without being bound to a name.
        var twice = p.NewFunction("twice", (args, _) => 2 * Int64Of(args[0]));
        Assert.Equal("twice", StrOf(twice.Attr("__name__")));
        MustEval(p, "def apply(f, xs):\n    return [f(x) for x in xs]");
        Assert.Equal("[2, 4]", MustRepr(MainModule(p).CallMethod("apply", twice, p.NewList(1, 2))));
        Assert.Throws<ArgumentNullException>(() => p.NewFunction("nil", null!));
        Assert.Throws<ArgumentException>(() => p.Bind("", (_, _) => null));

        // Binding a name again replaces the function.
        p.Bind("host_none", (_, _) => "replaced");
        Assert.Equal("replaced", EvalAs<StrValue>(p, "host_none()").Value);
    }

    [Fact]
    public void BindReceivesObjects()
    {
        var p = NewPy();
        ObjectValue? kept = null;
        p.Bind("host_touch", (args, _) =>
        {
            var d = args[0].As<DictValue>();
            d.Set("touched", true);
            kept = d;
            return d;
        });
        MustEval(p, "d = {}\nres = host_touch(d)");
        Assert.Equal("{'touched': True}", EvalRepr(p, "d"));
        Assert.Equal("True", EvalRepr(p, "res is d"));
        // The function may keep the handle beyond the call.
        Assert.Equal(1, kept!.Len());
    }

    [Fact]
    public void HostErrorsRaiseInPython()
    {
        var p = NewPy();

        p.Bind("host_fail", (_, _) => throw new InvalidOperationException("nope from host"));
        Assert.Equal("RuntimeError: nope from host", PyTry(p, "host_fail()"));

        // A wrong argument type surfaces the cast failure the same way.
        p.Bind("host_cast", (args, _) => args[0].As<IntValue>());
        Assert.Equal("RuntimeError: python: value is str, not IntValue", PyTry(p, "host_cast('x')"));

        // Re-raise: the host function calls back into Python, which raises an exception
        // instance made beforehand; the function lets the PythonError through unchanged.
        MustEval(p, "original = ValueError('orig')\ndef raiser():\n    raise original");
        var m = MainModule(p);
        p.Bind("host_reraise", (_, _) => m.CallMethod("raiser"));
        MustEval(p, "try:\n    host_reraise()\nexcept ValueError as e:\n    caught = e");
        Assert.Equal("True", EvalRepr(p, "caught is original"));
        // A wrapped PythonError still re-raises the instance.
        p.Bind("host_wrap", (_, _) =>
        {
            try
            {
                return m.CallMethod("raiser");
            }
            catch (PythonError e)
            {
                throw new InvalidOperationException("wrapped", e);
            }
        });
        MustEval(p, "try:\n    host_wrap()\nexcept ValueError as e:\n    caught2 = e");
        Assert.Equal("True", EvalRepr(p, "caught2 is original"));
    }

    [Fact]
    public void ReentrantCallback()
    {
        var p = NewPy();
        MustEval(p, "def square(x):\n    return x * x");
        var m = MainModule(p);
        p.Bind("host_sum_squares", (args, _) =>
        {
            long total = 0;
            foreach (var a in args) total += Int64Of(m.CallMethod("square", a));
            return p.Eval($"{total} + 0").ThrowIfError().Value;
        });
        Assert.Equal(14, EvalAs<IntValue>(p, "host_sum_squares(1, 2, 3)").ToInt64());
        // Three levels: Python, host, Python, host.
        p.Bind("host_depth", (args, _) =>
        {
            long n = Int64Of(args[0]);
            return n == 0 ? 0 : MustEval(p, $"host_depth({n - 1}) + 1").Value;
        });
        Assert.Equal(5, EvalAs<IntValue>(p, "host_depth(5)").ToInt64());
    }

    [Fact]
    public void CallbackDoesNotBlockOtherThreads()
    {
        var p = NewPy();
        p.Bind("host_wait", (_, _) =>
        {
            var other = Task.Run(() => p.Eval("40 + 2").ThrowIfError());
            if (!other.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("the other thread's Eval did not complete: deadlock");
            return "ok";
        });
        Assert.Equal("ok", EvalAs<StrValue>(p, "host_wait()").Value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string PinThing(Python p)
    {
        var h = EvalAs<ObjectValue>(p, "t");
        MustEval(p, "del t");
        Assert.Equal("False", EvalRepr(p, "wr() is None"));
        return h.TypeName;
    }

    [Fact]
    public void HandleKeepsObjectAlive()
    {
        var p = NewPy();
        MustEval(p, "import weakref\nclass Thing:\n    pass\nt = Thing()\nwr = weakref.ref(t)");
        // An object referenced only from the host survives Python dropping it.
        Assert.Equal("__main__.Thing", PinThing(p));
        // The handle is unreachable now. Its finalizer only queues the release; the next call
        // sends it.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (EvalRepr(p, "wr() is None") == "True") break;
            Assert.True(DateTime.UtcNow < deadline, "object not released after the host handle was dropped");
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void CallCancellation()
    {
        var p = NewPy();
        MustEval(p, "def spin():\n    while True:\n        pass");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        Assert.ThrowsAny<OperationCanceledException>(() => MainModule(p).CallMethod("spin", cts.Token));
        Assert.Equal("2", EvalRepr(p, "1+1"));
    }

    [Fact]
    public void CancellationReachesThroughHostFunction()
    {
        var p = NewPy();
        MustEval(p, "def spin():\n    while True:\n        pass");
        var m = MainModule(p);
        // The outer call's token interrupts the loop a host function started without a token.
        p.Bind("host_spin", (_, _) => m.CallMethod("spin"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        Assert.ThrowsAny<OperationCanceledException>(() => p.Eval("host_spin()", cts.Token));
        Assert.Equal("2", EvalRepr(p, "1+1"));

        // A nested call with its own token that does not fire leaves the outer call interruptible.
        using var never = new CancellationTokenSource();
        p.Bind("host_quick", (_, _) => p.Eval("1", never.Token).Value);
        using var cts2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        Assert.ThrowsAny<OperationCanceledException>(() => p.Eval("host_quick()\nwhile True:\n    pass", cts2.Token));
        Assert.Equal("2", EvalRepr(p, "1+1"));
    }

    [Fact]
    public void ValueHelpers()
    {
        Assert.Equal("frozenset", Kind.FrozenSet.PythonName());
        Assert.Equal("kind(99)", ((Kind)99).PythonName());
        var e = Assert.Throws<InvalidCastException>(() => Value.Of("x").As<IntValue>());
        Assert.Contains("value is str", e.Message);
        Assert.Equal(Kind.None, Value.Of((string?)null).Kind);
        Assert.Equal(Kind.None, Value.Of((byte[]?)null).Kind);
        byte[] b = "abc"u8.ToArray();
        var bv = Value.Of(b).As<BytesValue>();
        b[0] = (byte)'z';
        Assert.Equal("abc"u8.ToArray(), bv.ToArray());
        Assert.Equal(3, bv.Length);
        var big = Value.Of(ulong.MaxValue);
        Assert.True(big.IsBig);
        Assert.Equal("18446744073709551615", big.ToString());
        var small = Value.Of(new BigInteger(5));
        Assert.False(small.IsBig);
        Assert.True(small.TryGetInt64(out long i));
        Assert.Equal(5, i);
        Assert.Equal(Value.Of(5), small);
        Value implicitInt = 5;
        Assert.Equal(small, implicitInt);
        Value implicitStr = "s";
        Assert.Equal("s", implicitStr.As<StrValue>().Value);
        Assert.Equal("None", Value.None.ToString());
        Assert.Equal("True", Value.Of(true).ToString());
    }
}
