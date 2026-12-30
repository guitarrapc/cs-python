# CPython's own test suite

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
