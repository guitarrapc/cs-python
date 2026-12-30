using System.Diagnostics;
using System.Runtime.CompilerServices;
using CsPython;

// What a consumer of the package does first: evaluate, exchange values, bind a function.
var watch = Stopwatch.StartNew();
using var python = new Python();
var result = python.Eval("import sys, json\njson.dumps({'version': sys.version.split()[0], 'power': 2 ** 100})");
if (result.Error != null)
{
    Console.Error.WriteLine($"package-smoke: {result.Error}");
    return 1;
}
string value = ((StrValue)result.Value!).Value;
Console.WriteLine(value);
Console.WriteLine($"{(RuntimeFeature.IsDynamicCodeSupported ? "JIT" : "NativeAOT")}, {watch.ElapsedMilliseconds} ms to the first result");
if (value != "{\"version\": \"3.14.6\", \"power\": 1267650600228229401496703205376}")
{
    Console.Error.WriteLine("package-smoke: unexpected result");
    return 1;
}

python.Bind("host_upper", (args, _) => Value.Of(((StrValue)args[0]).Value.ToUpperInvariant()));
var bound = python.Eval("host_upper('hello')");
if (bound.Value is not StrValue { Value: "HELLO" })
{
    Console.Error.WriteLine($"package-smoke: host_upper gave {bound.Value} {bound.Error}");
    return 1;
}

// The default configuration gives nothing of the host.
var sandboxed = python.Eval("import os\nos.listdir('/etc')");
if (sandboxed.Error is not PythonError { Type: "FileNotFoundError" })
{
    Console.Error.WriteLine($"package-smoke: the sandbox answered {sandboxed.Value} {sandboxed.Error}");
    return 1;
}
return 0;
