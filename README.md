# cs-python

[![CI](https://github.com/guitarrapc/cs-python/actions/workflows/ci.yml/badge.svg)](https://github.com/guitarrapc/cs-python/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/CsPython.svg)](https://www.nuget.org/packages/CsPython)

**CPython in pure C# — embed and run Python anywhere .NET runs. No native
CPython, no Python install, one binary with NativeAOT.**

`cs-python` runs CPython compiled to WebAssembly and translated to C# by
[wasm2cs](https://github.com/guitarrapc/wasm2cs), kept in
[pythonwasm2cs](https://github.com/guitarrapc/pythonwasm2cs). It gives .NET programs a
real CPython runtime with an embedded standard library, without a native
CPython, without a Python installation, and without shipping a wasm runtime.

The library is built for embedding Python safely. A host application can
create isolated interpreters, decide exactly what each interpreter can see or
touch, call Python from C# and C# from Python with typed values and live
object handles, and run agent-generated Python with explicit controls over
filesystem, environment, stdio, networking, subprocesses, memory, and
cancellation.

cs-python is the .NET counterpart of
[go-python](https://github.com/goccy/go-python): the same `python.wasm` and
the same embedding protocol, with C# as the output.
[Differences from go-python](#differences-from-go-python) lists where the two
part.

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

- **The interpreter is C#, with no wasm runtime.** CPython is compiled to
  WebAssembly and then translated to C# by
  [wasm2cs](https://github.com/guitarrapc/wasm2cs), in
  [`guitarrapc/pythonwasm2cs`](https://github.com/guitarrapc/pythonwasm2cs).
  Applications reference the `CsPython` package and build with the .NET SDK;
  ReadyToRun or NativeAOT compiles the interpreter ahead of time. The one
  native part is wasm2cs's helper of a few kilobytes that turns a fault on the
  guard pages into a trap (Linux and macOS; the package carries it, and a
  NativeAOT binary links it in).
- **Real CPython with an embedded standard library.** pythonwasm2cs carries a
  trimmed CPython `Lib/` tree as a resource of its assembly. A default
  `PythonConfig` serves it from a private in-memory filesystem, so a library
  embedding never touches the host disk.
- **A typed C# <-> Python bridge.** Values cross the boundary typed, following
  Python's own data model: immutable built-ins by value, every other object as
  an identity-preserving handle. Call Python functions and methods from C# with
  positional and keyword arguments; expose C# functions to Python as ordinary
  builtin functions. Nothing is stringified in transit.
- **Auto-generated end-to-end.** pythonwasm2cs translates
  [`goccy/python-wasm`](https://github.com/goccy/python-wasm)'s `python.wasm`
  by one script, deterministically: its CI generates the code again and
  requires the committed code, byte for byte. Updating the upstream release
  refreshes the interpreter without hand-writing any of it.
- **End-to-end provenance.** `python.wasm` and the standard library archive are
  protected by
  [GitHub artifact attestations](https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations),
  which pythonwasm2cs's CI verifies before translating, and both packages are
  attested by the workflows that release them.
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
  Python-like command entry point for `python -c <command>`,
  `python -m <module>`, `python <file.py> [args...]` and the interactive
  prompt.
- **NativeAOT-friendly build.** Because this is plain C#, an embedding
  application publishes as one native binary: the command is a single 20 MB
  executable with the interpreter and the standard library inside.

## Status

The checked-in upstream artifacts currently track
[`goccy/python-wasm`](https://github.com/goccy/python-wasm) `v0.3.0`, which
builds CPython 3.14.6 with the wasmify `v0.6.17` toolchain, translated by
wasm2cs: the NuGet package
[`PythonWasm2Cs`](https://www.nuget.org/packages/PythonWasm2Cs) `0.1.3`.
`python.wasm` translates without a change to wasm2cs or to the module.

The main API supports expression / statement evaluation with persistent
`__main__` globals per instance, running script files, standard-library
imports, stdout/stderr capture, typed values and live object handles in both
directions, C# functions callable from Python, isolated instances, in-memory
filesystems, filesystem/network/subprocess policy hooks, memory caps, and
cancellation.

The command front-end supports `-c`, `-m`, script files, a program on standard
input (no argument, or `-`), the interactive prompt (the `code` module's
console, without line editing), `-V`, and `-m pip install` for pure-Python
packages. Other `python` options are not implemented.

CI builds it, runs the tests and runs the NativeAOT command on Linux (x64 and
arm64), macOS (arm64) and Windows (x64). The tests that start a host process
are skipped on Windows. The packed `CsPython` package is run by a program that
references it on each of them, under the JIT and as a NativeAOT binary.

CPython's own regression tests (`Lib/test`) run on the interpreter too: 412 of
434 test files pass, and what fails is in python-wasm's build or its trimmed
standard library, not in the translation. See
[docs/cpython-tests.md](docs/cpython-tests.md).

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

Three limits bound what the code can use of the host: `MaxMemoryBytes` for
memory, a `CancellationToken` for time (see below), and the stack. A script
that raises `sys.setrecursionlimit` out of reach, or builds an object nested
millions deep, recurses past what CPython's own check stops; the call then
ends with a `PythonHostException` ("call stack exhausted") instead of a .NET
stack overflow, which would end the process. The instance still answers
afterwards, but what the abandoned call held is not released: dispose it. A
smaller `StackBytes` reaches that end sooner (filling the default 256 MiB
takes several seconds). cs-python has had no security audit.

To give the interpreter files of your own, build the filesystem first:
`PythonFileSystem.NewStdlibMemory()` returns the default in-memory filesystem
to add to (`AddFile`, `AddDirectory`), `PythonFileSystem.Host()` is the host
filesystem (how the command runs) and `PythonFileSystem.HostDirectory(dir)`
the host filesystem scoped to one directory. A host filesystem has no
standard library, so mount the in-memory one on it, as the command does;
nothing is written to the host for it:

```csharp
using var p = new Python(new PythonConfig
{
    FileSystem = PythonFileSystem.Host(),
    StdlibFileSystem = PythonFileSystem.NewStdlibMemory(),
    StdlibDir = PythonFileSystem.StdlibMount, // "/cspython-stdlib"
});
```

`PythonFileSystem.ExtractStdlib()` unpacks the library into a temporary
directory instead, for a `StdlibDir` that is a real directory of the host.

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

### Install packages

The interpreter's modules are the ones compiled into it, so a package installs
when it is pure Python: a wheel tagged `none-any`. pip itself cannot run in the
interpreter; the host does its part. `PythonPackages.ResolveAsync` finds the
wheels of a requirement and of what it requires on PyPI, checks each against
the index's SHA-256, and `InstallWheels` unpacks them into the instance's file
system (`/site-packages` of the in-memory one) and puts that on `sys.path`:

```csharp
var wheels = await PythonPackages.ResolveAsync(["attrs>=23", "python-dateutil"]);

using var p = new Python();
p.InstallWheels(wheels);
p.Eval("import attrs, dateutil.parser").ThrowIfError();
```

The download is the host's, so it needs no network grant for the guest, and
the wheels can be resolved once and installed into many instances.
`InstallWheel(stream)` takes a wheel from anywhere else. A wheel is held
in memory while it installs, so one larger than 128 MiB, or that unpacks to
more than 512 MiB, is refused.

The command does the same for `pip install`, into
`cspython/site-packages` under the user's local application data (or
`CSPYTHON_SITE_PACKAGES`, or `--target`), which it adds to `sys.path`:

```sh
cspython -m pip install rich
cspython -c 'from rich import print; print("[bold]hello[/bold]")'
```

What does not install, and is refused with a message that says why:

- **Packages with compiled code**: numpy, pandas, pydantic (its core),
  PyYAML, MarkupSafe and with it Jinja2. A C extension would have to be
  compiled into `python.wasm` itself; nothing loads one afterwards.
- **Packages that only ship source** to build.

A pure-Python package can still fail at import when it needs a standard
module this build of CPython leaves out: `zlib` (and so `gzip` and `zipfile`
compression), `bz2`, `lzma`, `ssl`, `sqlite3`, `ctypes`, `mmap`, and threads
that actually start. `requests` installs, for example, but its import needs
`zlib`. The resolver picks one version per package and does not backtrack:
pin a version when two requirements disagree.

### Samples

[samples/](samples/) has two programs that leave the work to Python: the
Mandelbrot set from complex numbers and a comprehension, and Conway's Game of
Life from a set and a `Counter`. Python returns the picture as `bytes`, and C#
saves it.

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

The translated interpreter and the embedded standard library are made from
release artifacts of `goccy/python-wasm`, in
[pythonwasm2cs](https://github.com/guitarrapc/pythonwasm2cs). You can verify
that the packages came from the release workflows without a GitHub access
token:

```sh
gh release download v0.1.0 -R guitarrapc/cs-python -p 'CsPython.*.nupkg'
gh attestation verify CsPython.0.1.0.nupkg -R guitarrapc/cs-python \
  --signer-workflow guitarrapc/cs-python/.github/workflows/ci.yml --source-ref refs/tags/v0.1.0

gh release download v0.1.3 -R guitarrapc/pythonwasm2cs -p 'PythonWasm2Cs.*.nupkg'
gh attestation verify PythonWasm2Cs.0.1.3.nupkg -R guitarrapc/pythonwasm2cs \
  --signer-workflow guitarrapc/pythonwasm2cs/.github/workflows/ci.yml --source-ref refs/tags/v0.1.3
```

nuget.org adds its repository signature to the package it serves, which
changes the file, so the attestation is of the GitHub release's copy.

pythonwasm2cs's CI verifies the signed upstream provenance of `python.wasm` and
the standard library archive, translates them again and requires the committed
code before it packs (`scripts/verify-attestation.sh`, `scripts/gen-python.sh`
and `scripts/verify-generated.sh` there), so a release must preserve the
signed upstream artifacts.

## Resource footprint

The runtime cost is different from a small hand-written interpreter. This
library embeds a CPython standard library archive and depends on a
wasm2cs-translated CPython engine, so cold builds and interpreter startup are
heavier than a typical .NET dependency. In exchange, applications get a
CPython runtime that is managed code, whose host access is mediated through
C#.

For local measurements, run:

```sh
dotnet test CsPython.slnx -c Release
dotnet run -c Release --project bench/CsPython.Bench
```

`bench/CsPython.Bench` runs the workloads of go-python's benchmark. Both were
measured on the same machine (Linux x64, 4 cores of a cloud VM; cs-python as a
NativeAOT binary on .NET 11, median of 20 runs; go-python `v0.4.0` on Go 1.27,
`go test -bench`):

| workload | cs-python | go-python |
| --- | ---: | ---: |
| `fib(28)` (recursive calls) | 77.7 ms | 83.3 ms |
| `sum(range(200000))` (loop) | 14.5 ms | 10.7 ms |
| interpreter startup (`new` + `Dispose`) | 16.8 ms | 27.5 ms |

The two run the same `python.wasm`. Startup is the default `PythonConfig`:
instances share the bytes of the in-memory standard library until one writes
to a file, and the bytecode of the modules CPython compiles as it starts is
taken from the first instance and given to the later ones; what remains is
CPython's own boot. The first instance in a process takes about 55 ms. Under
the JIT it also pays for compiling the interpreter's methods (close to a
second); ReadyToRun or NativeAOT removes that.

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
  check to raise `RecursionError` first, and the interpreter is translated
  with wasm2cs's `--stack-checks`, which turns a recursion that still reaches
  the end of the stack into a trap. C# functions bound into Python run on that
  thread, with the caller's `ExecutionContext`.
- **The command does more.** go-python's command takes `-c` and a script
  file. This one also takes `-m`, a program on standard input and the
  interactive prompt, and starts the program in the directory the command was
  started in, so relative paths are the host's.
- **Pure-Python packages install.** `PythonPackages` and `-m pip install`
  resolve and unpack wheels on the host. Neither library loads a C extension.
- **`sysconfig` has its build data.** `python.wasm`'s build generates
  `_sysconfigdata__wasi_wasm32-wasi`, which the standard library archive does
  not carry, so `sysconfig.get_config_var` and `zoneinfo` fail to import it.
  cs-python supplies the module.
- **`subprocess` finds a program by name.** The interpreter cannot fork, and
  its `subprocess` starts a program with `posix_spawn`, which takes a path:
  `subprocess.run(["uname"])` fails with the standard library as python-wasm
  ships it. Here a bare name is looked up on `PATH` in the guest's file system
  first, as a `python` process does.
- **No `MemoryReserveBytes`.** wasm2cs always reserves the memory's address
  space up front.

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
