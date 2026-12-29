using System.Text;
using Xunit;

namespace CsPython.Tests;

/// <summary>The examples of README.md, so that what it shows keeps compiling and giving what it says.</summary>
public sealed class ReadmeTests
{
    [Fact]
    public void EvaluatePython()
    {
        using var p = new Python();

        PythonResult res = p.Eval("""
            import json, math
            print(json.dumps({"sqrt2": round(math.sqrt(2), 6)}))
            """);
        if (res.Error is not null)
        {
            throw res.Error; // PythonError: the uncaught exception
        }
        Assert.Equal("{\"sqrt2\": 1.414214}\n", res.Stdout);
    }

    [Fact]
    public void CallingBetweenCSharpAndPython()
    {
        using var p = new Python();

        // C# -> Python: define a function, fetch it as a first-class value, call it.
        p.Eval("def add(a, b=0):\n    return a + b");
        var add = p.Eval("add").Value.As<FunctionValue>();
        Value sum = add.Call(40, new Kwarg("b", 2));
        Assert.Equal(42, sum.As<IntValue>().ToInt64());

        // Python objects cross as handles, not copies.
        p.Eval("class Counter:\n    def __init__(self): self.n = 0\n    def inc(self): self.n += 1\nc = Counter()");
        var obj = p.Eval("c").Value.As<ObjectValue>();
        Assert.Equal("__main__.Counter", obj.TypeName);
        obj.CallMethod("inc"); // mutates the object Python sees
        Assert.Equal(1, p.Eval("c.n").Value.As<IntValue>().ToInt64());
        Assert.Equal(obj, p.Eval("c").Value); // the same object

        // Modules and containers are typed handles too.
        ModuleValue json = p.Import("json");
        DictValue d = p.NewDict(new DictItem("a", 1));
        Value s = json.CallMethod("dumps", d, new Kwarg("sort_keys", true));
        Assert.Equal("{\"a\": 1}", s.As<StrValue>().Value);

        // Python -> C#: expose a C# function as a Python builtin function.
        p.Bind("cs_upper", (args, kwargs) => args[0].As<StrValue>().Value.ToUpperInvariant());
        Assert.Equal("HELLO", p.Eval("cs_upper('hello')").Value.As<StrValue>().Value);
    }

    [Fact]
    public void TighterSandbox()
    {
        using var p = new Python(new PythonConfig
        {
            Env = ["APP_MODE=agent"],
            MaxMemoryBytes = 64 << 20,
            Resolve = host => host == "api.example.com",
            Dial = (network, host, ip, port) => host == "api.example.com" && port == 443,
        });

        PythonResult res = p.Eval("sum(range(101))").ThrowIfError();
        Assert.Equal(5050, res.Value.As<IntValue>().ToInt64());

        // What was not granted is not there.
        Assert.IsType<PythonError>(p.Eval("open('/etc/passwd')").Error);
        Assert.IsType<PythonError>(p.Eval("import socket; socket.create_connection(('example.org', 80))").Error);
        Assert.Equal("agent", p.Eval("import os; os.environ['APP_MODE']").Value.As<StrValue>().Value);
    }

    [Fact]
    public void InterruptLongRunningEvaluation()
    {
        using var p = new Python();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        Assert.ThrowsAny<OperationCanceledException>(() => p.Eval("while True:\n    pass", cts.Token));
        Assert.Equal(2, p.Eval("1 + 1").Value.As<IntValue>().ToInt64()); // p stays usable
    }

    [Fact]
    public void RunScriptFile()
    {
        var fs = PythonFileSystem.NewStdlibMemory();
        fs.AddFile("app/main.py", Encoding.UTF8.GetBytes("import sys\nprint('args:', sys.argv[1:])\nsys.exit(3)\n"));
        using var stdout = new MemoryStream();
        using var p = new Python(new PythonConfig { FileSystem = fs, Stdout = stdout });

        var exit = Assert.Throws<PythonExitException>(() => p.RunFile("/app/main.py", ["arg1"]));
        Assert.Equal(3, exit.ExitCode); // the script called sys.exit(3)
        Assert.Equal("args: ['arg1']\n", Encoding.UTF8.GetString(stdout.ToArray()));
    }
}
