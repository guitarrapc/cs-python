# cs-python

[![CI](https://github.com/guitarrapc/cs-python/actions/workflows/ci.yml/badge.svg)](https://github.com/guitarrapc/cs-python/actions/workflows/ci.yml)

**CPython in pure C# — embed and run Python anywhere .NET runs. No native
library, no Python install, one binary with NativeAOT.**

`cs-python` runs CPython compiled to WebAssembly and translated to C# by
[wasm2cs](https://github.com/guitarrapc/wasm2cs), kept in
[pythonwasm2cs](https://github.com/guitarrapc/pythonwasm2cs). It gives .NET programs a
real CPython runtime with an embedded standard library, without P/Invoke,
without a native Python installation, and without shipping a wasm runtime.

The library is built for embedding Python safely. A host application can
create isolated interpreters, decide exactly what each interpreter can see or
touch, call Python from C# and C# from Python with typed values and live
object handles, and run agent-generated Python with explicit controls over
filesystem, environment, stdio, networking, subprocesses, memory, and
cancellation.

cs-python is the .NET counterpart of
[go-python](https://github.com/goccy/go-python): the same `python.wasm`, the
same embedding protocol, with C# as the output. This page follows go-python's
README section by section; [Differences from go-python](#differences-from-go-python)
lists where the two part.

## Why this library

.NET has two ways to run Python in-process today, and each gives something up:

- [Python.NET](https://github.com/pythonnet/pythonnet) and
  [CSnakes](https://github.com/tonybaloney/CSnakes) load a native CPython. The
  Python is real, but it must be installed or shipped for every platform, and
  it runs in the host's address space with the host's rights: nothing confines
  it.
- [IronPython](https://github.com/IronLanguages/ironpython3) is managed code,
  but it is a reimplementation of Python 3.4 and does not have CPython's
  C-backed modules.

`cs-python` takes a different path: CPython is built to WebAssembly, then the
wasm is translated into ordinary C#. The result keeps the deployment
advantages of a managed dependency while running the CPython runtime and a
bundled CPython standard library, and what it keeps of WebAssembly is the
part that matters for safety: the interpreter's memory is a linear memory of
its own, and every system call it makes goes through a host layer that
refuses by default.

This matters most when Python code is produced or selected by an AI agent. The
host process can execute familiar Python while still enforcing a C#-side
policy before the guest reaches host resources.

## Features

- **Pure C#, no native library, no wasm runtime.** CPython is compiled to
  WebAssembly and then translated to C# by
  [wasm2cs](https://github.com/guitarrapc/wasm2cs), in
  [`guitarrapc/pythonwasm2cs`](https://github.com/guitarrapc/pythonwasm2cs).
  Applications reference a project and build with the .NET SDK; ReadyToRun or
  NativeAOT compiles the interpreter ahead of time.
- **Real CPython with an embedded standard library.** pythonwasm2cs carries a
  trimmed CPython `Lib/` tree as a resource of its assembly. A default
  `PythonConfig` serves it from a private in-memory filesystem, so a library
  embedding never touches the host disk.
- **A typed C# <-> Python bridge.** Values cross the boundary typed, following
  Python's own data model: immutable built-ins by value, every other object as
  an identity-preserving handle. Call Python functions and methods from C# with
  positional and keyword arguments; expose C# functions to Python as ordinary
  builtin functions. Nothing is stringified in transit.
- **Reproducible from upstream.** pythonwasm2cs translates
  [`goccy/python-wasm`](https://github.com/goccy/python-wasm)'s `python.wasm`
  by one script, and the translation is deterministic: its CI generates the
  code again and requires the committed code, byte for byte.
- **End-to-end provenance.** `python.wasm` and the standard library archive are
  protected by
  [GitHub artifact attestations](https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations).
  pythonwasm2cs's `scripts/verify-attestation.sh` checks the signed release
  provenance of both, and its CI runs it before translating and testing.
- **Isolated multi-instance API.** Each `Python` owns its own module instance,
  linear memory, WASI host, and CPython runtime. Instances run concurrently
  with independent globals and filesystem state.
- **Sandboxed by default.** The default `PythonConfig` denies every capability;
  each one is granted explicitly:
  - filesystem backends with `FileSystem` — a private in-memory one (the
    default), `PythonFileSystem.Host()`, `PythonFileSystem.HostDirectory(dir)`,
    or your own `IWasiFileSystem`;
  - guest environment variables with `Env` (the host's environment is not
    leaked);
  - guest `stdin`, `stdout`, and `stderr` with explicit `Stream` values;
  - hostname resolution with `Resolve`;
  - outbound connect destinations with `Dial`;
  - host subprocess execution with `Exec`;
  - wasm linear-memory growth with `MaxMemoryBytes`;
  - long-running Python code with `CancellationToken` cancellation.
- **Guarded memory.** The interpreter's memory lies in an address-space
  reservation of its own with guard pages (64-bit Linux, macOS and Windows): an
  out-of-bounds access in CPython or in a C extension is a trap, not a write
  into the host's memory.
- **Python command front-end.** `src/CsPython.Cli` and `PythonCli` provide a
  Python-like command entry point: `python -c <command>`, `python -m <module>`,
  `python <file.py> [args...]`, a program on standard input, and the
  interactive prompt.
- **One native binary.** Published with NativeAOT, the command is a single
  14 MB executable with the interpreter and the standard library inside; it
  starts and prints in about 0.1 s.

## Status

The checked-in upstream artifacts currently track
[`goccy/python-wasm`](https://github.com/goccy/python-wasm) `v0.3.0`, which
builds CPython 3.14.6 with the wasmify `v0.6.17` toolchain, translated by
wasm2cs `v0.23.4`: the NuGet package
[`PythonWasm2Cs`](https://www.nuget.org/packages/PythonWasm2Cs) `0.1.1`.
`python.wasm` translates without a change to wasm2cs or to the module.

The main API supports expression / statement evaluation with persistent
`__main__` globals per instance, running script files, standard-library
imports, stdout/stderr capture, typed values and live object handles in both
directions, C# functions callable from Python, isolated instances, in-memory
filesystems, filesystem/network/subprocess policy hooks, memory caps, and
cancellation.

The command front-end supports `-c`, `-m`, script files, a program on standard
input (no argument, or `-`), the interactive prompt (the `code` module's
console, without line editing) and `-V`. Other `python` options are not
implemented.

CI builds it, runs the tests and runs the NativeAOT command on Linux (x64 and
arm64), macOS (arm64) and Windows (x64). The tests that start a host process
are skipped on Windows. The packed `CsPython` package is run by a program that
references it on each of them, under the JIT and as a NativeAOT binary.

### CPython's own test suite

`scripts/cpython-tests.sh` runs CPython 3.14.6's regression tests (`Lib/test`)
on the translated interpreter, each test file in a process of its own:

| Result | Test files |
|---|---:|
| success | 412 |
| failure | 13 |
| no tests ran (Windows only, needs the network, ...) | 8 |
| timeout (600 s) | 0 |
| trap | 1 |
| **total** | **434** |

31,019 tests ran, 22 failed and 3,492 were skipped (NativeAOT, Linux x64,
wasm2cs `v0.23.4`).

The same `python.wasm` was run on wasmtime for comparison. Every remaining
failure is one of these:

- **Left out of the standard library archive**: `test_ensurepip`, `test_venv`
  (`ensurepip`), `test_frozen` (a frozen test module) and four tests of
  `test_pydoc` (`pydoc_data`).
- **How python-wasm builds and embeds CPython** (the same on wasmtime):
  `test_sys`, `test_inspect`, `test_pydoc`, `test_rlcompleter`, and the trap of
  `test_capi` (`unreachable` in `test_critical_sections_gc`).
- **WASI's `stat` has no permission bits**, so `chmod` does not show in
  `st_mode`: two tests of `test_posix` and one of `test_shutil`. wasmtime
  skips them, since it cannot make the links they use.
- **The test expects wasmtime's answer**: `test_posixpath` wants `EILSEQ` for
  a name that is not UTF-8 on WASI; this file system answers `ENOENT`, as
  Linux does.
- **No `sys.executable`**: `test_doctest` starts `python` from itself.
- **The test or the script**: `test_importlib` (its own skip fails) and
  `test_sysconfig` (the script stands in for the build's configuration
  module).

This build has no threads, `zlib`, `ssl`, `sqlite3`, `ctypes`, `bz2` or
`lzma` (python-wasm does not link them), which is most of what is skipped.

## Installation

```sh
dotnet add package CsPython
```

The translated interpreter comes with it, as the `PythonWasm2Cs` package it
depends on. `cs-python` requires .NET 11.

## Synopsis

### Evaluate Python

```csharp
using CsPython;

using var p = new Python();

PythonResult res = p.Eval("""
    import json, math
    print(json.dumps({"sqrt2": round(math.sqrt(2), 6)}))
    """);
if (res.Error is not null)
{
    throw res.Error; // PythonError: the uncaught exception
}
Console.Write(res.Stdout);
```

`PythonResult.Value` is the value of the source's last expression statement
(the REPL's "value of the last line"), `PythonResult.Error` an uncaught
exception as a `PythonError` (type, message, traceback, and the live exception
instance), `PythonResult.Stdout` / `PythonResult.Stderr` what the code printed.
`Eval` itself throws only for a host failure (a wasm trap, a cancellation), as
`PythonHostException` or `OperationCanceledException`.

### Calling between C# and Python

```csharp
using var p = new Python();

// C# -> Python: define a function, fetch it as a first-class value, call it.
// Arguments and results are typed Values; Kwarg passes keyword arguments.
p.Eval("def add(a, b=0):\n    return a + b");
var add = p.Eval("add").Value.As<FunctionValue>();
Value sum = add.Call(40, new Kwarg("b", 2));
Console.WriteLine(sum.As<IntValue>().ToInt64()); // 42

// Python objects cross as handles, not copies: the same object, its methods,
// and its state remain live on the C# side.
p.Eval("class Counter:\n    def __init__(self): self.n = 0\n    def inc(self): self.n += 1\nc = Counter()");
var obj = p.Eval("c").Value.As<ObjectValue>(); // TypeName == "__main__.Counter"
obj.CallMethod("inc");                          // mutates the object Python sees
Console.WriteLine(obj.Equals(p.Eval("c").Value)); // True: same object

// Modules and containers are typed handles too.
ModuleValue json = p.Import("json");
DictValue d = p.NewDict(new DictItem("a", 1));
Value s = json.CallMethod("dumps", d, new Kwarg("sort_keys", true));
Console.WriteLine(s.As<StrValue>().Value); // {"a": 1}

// Python -> C#: expose a C# function as a Python builtin function.
p.Bind("cs_upper", (args, kwargs) => args[0].As<StrValue>().Value.ToUpperInvariant());
Console.WriteLine(p.Eval("cs_upper('hello')").Value.As<StrValue>().Value); // HELLO
```

Every value crosses the boundary typed, following Python's own data model.
A `Value` is one of the concrete types: `NoneValue`, `BoolValue`, `IntValue`
(arbitrary precision — `ToInt64()` or `ToBigInteger()`), `FloatValue`,
`ComplexValue`, `StrValue`, `BytesValue` cross by value; `ListValue`,
`TupleValue`, `DictValue`, `SetValue`, `FrozenSetValue`, `FunctionValue`,
`ClassValue`, `ModuleValue`, and every other object (an instance, an
exception, a generator, ...) cross as identity-preserving handles that all
derive from `ObjectValue` — Python's object protocol: `Attr` / `SetAttr`,
`Item` / `SetItem` / `DelItem`, `Len`, `Contains`, `Call` / `CallMethod`,
`Str` / `Repr`, `IsInstance`. Inspect a value with a C# `switch` on its type
(concrete cases first, `ObjectValue` last) or with `As<T>()` when the expected
type is known; `Kind` reports the runtime kind. C# `bool`, `int`, `long`,
`BigInteger`, `double`, `Complex`, `string` and `byte[]` convert to a `Value`
implicitly.

Only exact instances of the immutable built-ins cross by value: an `IntEnum`
member or a `str` subclass instance keeps its identity and attributes and
arrives as an object handle. Container subclasses get the container's typed
handle (an `OrderedDict` is a `DictValue` whose `TypeName` says
`collections.OrderedDict`). Handles hold the object alive in the interpreter
until the C# value is garbage collected or the instance is disposed. A C#
function receives its arguments the same way, returns one `Value` (null is
`None`), and raises in Python by throwing: a `PythonError` re-raises that
exact exception instance, any other exception becomes a `RuntimeError`.

### Run agent-generated code in a tighter sandbox

The default `PythonConfig` is already a deny-all sandbox: a private in-memory
filesystem pre-loaded with the standard library, an empty environment, no
host stdio, and no networking or subprocess access. Grant only what the code
needs:

```csharp
using var p = new Python(new PythonConfig
{
    Env = ["APP_MODE=agent"],
    MaxMemoryBytes = 64 << 20,
    Resolve = host => host == "api.example.com",
    Dial = (network, host, ip, port) => host == "api.example.com" && port == 443,
});

PythonResult res = p.Eval("sum(range(101))").ThrowIfError();
Console.WriteLine(res.Value.As<IntValue>().ToBigInteger()); // 5050
```

To give the interpreter files of your own, build the filesystem first:
`PythonFileSystem.NewStdlibMemory()` returns the default in-memory filesystem
to add to (`AddFile`, `AddDirectory`), `PythonFileSystem.Host()` is the host
filesystem (how the command runs) and `PythonFileSystem.HostDirectory(dir)`
the host filesystem scoped to one directory. With `Host()`, point `StdlibDir`
at the directory `PythonFileSystem.ExtractStdlib()` returns, as the guest
names it: `PythonFileSystem.GuestPath(PythonFileSystem.ExtractStdlib())`.

A guest's paths are POSIX paths on every host. On Windows, `Host()` gives the
guest one directory per drive, named by its letter: `C:\Users\me\data.txt` is
`/c/Users/me/data.txt` to Python, and `GuestPath` makes that conversion. The
command does it for the script it is given; paths inside a script are the
guest's.

### Interrupt a long-running evaluation

Cancel the token. The interpreter is stopped at the next bytecode boundary
by a host-side memory write (CPython's own eval-breaker mechanism, no guest
code executed on the busy instance) and the call throws
`OperationCanceledException`.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
try
{
    p.Eval("while True:\n    pass", cts.Token);
}
catch (OperationCanceledException)
{
    // p stays usable
}
```

A single long-running C-level operation (`10 ** 10 ** 8`) is not preempted
until it returns to the interpreter loop.

### Run a script file

```csharp
try
{
    p.RunFile("/app/main.py", ["arg1"]); // as __main__, sys.argv set
}
catch (PythonExitException e)
{
    Environment.Exit(e.ExitCode); // the script called sys.exit()
}
```

`RunFile` streams output to `PythonConfig.Stdout` / `PythonConfig.Stderr`
rather than capturing it, and `AddPath` prepends directories to `sys.path`.

### Use the command front-end

```sh
dotnet run -c Release --project src/CsPython.Cli -- -c 'import sys; print(sys.version)'
dotnet run -c Release --project src/CsPython.Cli -- ./script.py arg1 arg2
dotnet run -c Release --project src/CsPython.Cli -- -m json.tool data.json
dotnet run -c Release --project src/CsPython.Cli             # the >>> prompt
```

As one native binary:

```sh
dotnet publish src/CsPython.Cli -c Release -r linux-x64 -p:PublishAot=true -o out
out/cspython -c 'import sys; print(sys.version)'
```

Like `python`, the command does not sandbox: it runs on the host filesystem
with networking and subprocesses allowed.

## Verifying provenance

The `CsPython` package, as this repository's release workflow built it at the
tag:

```sh
gh release download v0.1.0 -R guitarrapc/cs-python -p 'CsPython.*.nupkg'
gh attestation verify CsPython.0.1.0.nupkg -R guitarrapc/cs-python \
  --signer-workflow guitarrapc/cs-python/.github/workflows/ci.yml --source-ref refs/tags/v0.1.0
```

The translated interpreter and the embedded standard library come from release
artifacts of `goccy/python-wasm`, by way of the `PythonWasm2Cs` package that
[pythonwasm2cs](https://github.com/guitarrapc/pythonwasm2cs) publishes. Each
step of that chain can be checked without a GitHub access token.

The package, as pythonwasm2cs's release workflow built it at the tag:

```sh
gh release download v0.1.1 -R guitarrapc/pythonwasm2cs -p 'PythonWasm2Cs.*.nupkg'
gh attestation verify PythonWasm2Cs.0.1.1.nupkg -R guitarrapc/pythonwasm2cs \
  --signer-workflow guitarrapc/pythonwasm2cs/.github/workflows/ci.yml --source-ref refs/tags/v0.1.1
```

nuget.org adds its repository signature to the package it serves, which
changes the file, so the attestation is of the GitHub release's copy.

What went into it, in a clone of pythonwasm2cs at that tag:

```sh
scripts/verify-attestation.sh   # needs curl, jq and gh
scripts/gen-python.sh           # download, check the pinned digests, translate
scripts/verify-generated.sh     # the generated code matches pythonwasm2cs.sha256
git status --short              # nothing: the committed code is what the translation gives
```

- `verify-attestation.sh` computes the SHA-256 digest of `python.wasm` and
  `python_stdlib.zip`, fetches the public attestation bundle for each digest
  from the GitHub attestations API, and runs `gh attestation verify --bundle`
  with `--signer-workflow goccy/python-wasm/.github/workflows/release.yml`.
- `gen-python.sh` translates `python.wasm` with wasm2cs at the tag its
  `external/wasm2cs` submodule pins.
- `verify-generated.sh` checks every generated file against the manifest.

pythonwasm2cs's CI runs all of these before it packs, on every push, pull
request and release tag.

## Resource footprint

The runtime cost is different from a small hand-written interpreter. This
library embeds a CPython standard library archive and depends on a
wasm2cs-translated CPython engine, so cold builds and interpreter startup are
heavier than a typical .NET dependency. In exchange, applications get a
CPython runtime with no native part, whose host access is mediated through
C#.

For local measurements, run:

```sh
dotnet test CsPython.slnx -c Release
dotnet run -c Release --project bench/CsPython.Bench
```

`bench/CsPython.Bench` runs the workloads of go-python's benchmark (median of
10 runs after 3 warm-up runs, Linux x64, 4 cores of a cloud VM, .NET 11.0.101):

| workload | cs-python, NativeAOT | cs-python, JIT | native CPython 3.13 |
| --- | ---: | ---: | ---: |
| `fib(28)` (recursive calls) | 66.3 ms | 114.0 ms | 37 ms |
| `sum(range(200000))` (loop) | 11.7 ms | 27.6 ms | 2.6 ms |
| interpreter startup (`new` + `Dispose`) | 36.3 ms | 63.1 ms | — |
| first instance in a process | 70 ms | 877 ms | — |

The native column is the system's `python3` on the same machine, a different
CPython version, for scale only. go-python's own figures (47.1 ms, 17.3 ms and
10.5 ms) were measured on another machine and are not comparable with these.

Startup is the default `PythonConfig`: the in-memory standard library is
inflated once per process and each instance is populated from that cache, then
CPython boots. Under the JIT the first instance also pays for compiling the
interpreter's methods; ReadyToRun or NativeAOT removes that.

## Differences from go-python

- **How the interpreter is referenced.** go-python requires
  [pythonwasm2go](https://github.com/goccy/pythonwasm2go) as a Go module.
  [pythonwasm2cs](https://github.com/guitarrapc/pythonwasm2cs) is the NuGet
  package `PythonWasm2Cs` in the same way. It also carries the standard library
  archive, which go-python keeps in its own repository.
- **The bridge is written by hand.** go-python vendors the Go bridge that
  wasmify generates (`python_wasm2go.go`). wasmify has no C# generator, so
  `src/CsPython/Instance.cs` calls the module's exports directly, following
  the protocol of python-wasm's `py.h`.
- **Errors are exceptions.** Host failures throw; only `Eval` reports a Python
  exception in its result (`PythonResult.Error`). `RunFile`, `Import` and the
  object protocol throw `PythonError`.
- **Guest code runs on a thread with a large stack.** The interpreter's C
  frames are on the host's stack, and a .NET stack overflow ends the process.
  Every call into an instance therefore runs on a pooled thread with a 256 MiB
  stack (`PythonConfig.StackBytes`), deep enough for CPython's own recursion
  check to raise `RecursionError` first in what was tried. C# functions bound
  into Python run on that thread, with the caller's `ExecutionContext`.
- **The command does more.** go-python's command takes `-c` and a script
  file. This one also takes `-m`, a program on standard input and the
  interactive prompt, and starts the program in the directory the command was
  started in, so relative paths are the host's.
- **`subprocess` finds a program by name.** The interpreter cannot fork, and
  its `subprocess` starts a program with `posix_spawn`, which takes a path:
  `subprocess.run(["uname"])` fails with the standard library as python-wasm
  ships it. Here a bare name is looked up on `PATH` in the guest's file system
  first, as a `python` process does.
- **No `MemoryReserveBytes`.** wasm2cs always reserves the memory's address
  space up front.

## Repository layout

| Path | What it is |
|---|---|
| `src/CsPython` | the library: `Python`, `PythonConfig`, the value model, the bridge |
| `src/CsPython.Cli` | the `cspython` command |
| `tests/CsPython.Tests` | the tests, ported from go-python's, and this page's examples |
| `bench/CsPython.Bench` | the timings above |
| `scripts` | running CPython's test suite |

## License

- **This repository is licensed under [MIT](./LICENSE).** That covers
  everything in it: the public API, the bridge, the command, the tests, the
  benchmarks and the scripts.
- **The [pythonwasm2cs](https://github.com/guitarrapc/pythonwasm2cs)
  dependency is not MIT**: it is the CPython 3.14.6 interpreter translated
  into C#, with a repackaged subset of its standard library. Both are
  derivative works of [CPython](https://github.com/python/cpython) and are
  distributed under CPython's own license, the Python Software Foundation
  License Agreement, in that repository
  ([`LICENSE`](https://github.com/guitarrapc/pythonwasm2cs/blob/main/LICENSE)).
  Its
  [`THIRD-PARTY.md`](https://github.com/guitarrapc/pythonwasm2cs/blob/main/THIRD-PARTY.md)
  names what else the interpreter carries (the libraries CPython bundles, the
  C and C++ runtime it is linked with, python-wasm's and wasmify's code).

### Using cs-python in your own project

- **A program that references `CsPython`** has the translated interpreter and
  the standard library archive in its output, whether it ships as assemblies
  or as a NativeAOT binary. The PSF License Agreement is permissive and
  expressly allows this — it grants the right to "reproduce, analyze, test,
  perform and/or display publicly, prepare derivative works, distribute, and
  otherwise use Python ... in any derivative version" (§2), including in
  commercial and closed-source products, with no copyleft. Your own code keeps
  its own license and does not inherit CPython's. The condition is
  attribution: retain CPython's copyright notice and the PSF license. Shipping
  pythonwasm2cs's `LICENSE`, `THIRD-PARTY.md` and `licenses/` (or a
  third-party-notices entry carrying them) alongside your binary covers CPython
  and what is linked with it.
- **Python code you run** on the interpreter, and its output, remain yours.

This summary is not legal advice; the license texts govern.
