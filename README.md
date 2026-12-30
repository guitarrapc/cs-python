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
are skipped on Windows. No NuGet package is published yet.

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
