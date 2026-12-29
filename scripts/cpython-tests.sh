#!/usr/bin/env bash
# Runs CPython's own regression tests (Lib/test of the CPython release the interpreter is built
# from) on the translated interpreter: each test file in a process of its own, so that a crash or
# a hang costs one file. Prints a summary and writes the logs and results.tsv to
# .cache/cpython-tests/out.
#
#   scripts/cpython-tests.sh                  every test file
#   scripts/cpython-tests.sh test_int test_re only these
#
# The standard library archive leaves Lib/test out, so the script fetches CPython's source for it.
# The tests run through the cspython command, published with NativeAOT, which does not sandbox:
# they see the host's file system and may start host programs, as under a python command.
# JOBS (default: the processors, 4 at most) and TIMEOUT (seconds a file may take, default 600) are
# read from the environment. Needs curl, tar, python3 and timeout.
set -euo pipefail

CPYTHON_VERSION=${CPYTHON_VERSION:-3.14.6}
CPYTHON_SHA256=${CPYTHON_SHA256:-7f77ccf3613ddadc74dfb8d6f8082581a8835115a25e1307d189f03aa750893e}
JOBS=${JOBS:-$(n=$(getconf _NPROCESSORS_ONLN); echo $((n > 4 ? 4 : n)))}
TIMEOUT=${TIMEOUT:-600}

root=$(cd "$(dirname "$0")/.." && pwd)
work="$root/.cache/cpython-tests"
src="$work/cpython-$CPYTHON_VERSION"
lib="$work/lib"
out="$work/out"
mkdir -p "$work"

digest() { (command -v sha256sum >/dev/null && sha256sum "$1" || shasum -a 256 "$1") | cut -d' ' -f1; }
if [ ! -d "$src/Lib/test" ]; then
	tgz="$work/cpython-$CPYTHON_VERSION.tar.gz"
	curl -fSL --proto '=https' --tlsv1.2 -o "$tgz.download" \
		"https://codeload.github.com/python/cpython/tar.gz/refs/tags/v$CPYTHON_VERSION"
	sum=$(digest "$tgz.download")
	if [ "$sum" != "$CPYTHON_SHA256" ]; then
		echo "cpython-tests: the CPython $CPYTHON_VERSION source has digest $sum, expected $CPYTHON_SHA256" >&2
		exit 1
	fi
	mv "$tgz.download" "$tgz"
	tar -xzf "$tgz" -C "$work" "cpython-$CPYTHON_VERSION/Lib/test"
fi

# What the tests import beside the standard library: the test package, and the build's
# configuration, which python.wasm's build generates and the archive does not carry.
rm -rf "$lib"
mkdir -p "$lib"
cp -R "$src/Lib/test" "$lib/test"
cat > "$lib/_sysconfigdata__wasi_wasm32-wasi.py" <<'PY'
build_time_vars = {'CONFIG_ARGS': '', 'PY_CFLAGS': '', 'PY_CFLAGS_NODIST': '', 'PY_STDMODULE_CFLAGS': '',
                   'PY_CORE_CFLAGS': '', 'PY_LDFLAGS_NODIST': '', 'HOST_GNU_TYPE': 'wasm32-unknown-wasip1',
                   'CC': 'clang', 'EXT_SUFFIX': '.so', 'SOABI': 'cpython-314-wasm32-wasi',
                   'MULTIARCH': 'wasm32-wasi', 'Py_DEBUG': 0, 'Py_GIL_DISABLED': 0, 'Py_ENABLE_SHARED': 0,
                   'LDFLAGS': '', 'CFLAGS': '', 'abs_builddir': '/', 'srcdir': '/', 'prefix': '/',
                   'exec_prefix': '/'}
PY
cat > "$work/run.py" <<'PY'
import os, sys
lib, tmp, name = sys.argv[1:4]
sys.path.insert(0, lib)
os.environ['TMPDIR'] = tmp
os.chdir(tmp)
sys.argv = ['regrtest', '--single-process', '-q', name]
from test.libregrtest.main import main
main()
PY

case "$(uname -s)-$(uname -m)" in
Linux-x86_64) rid=linux-x64 ;;
Linux-aarch64) rid=linux-arm64 ;;
Darwin-arm64) rid=osx-arm64 ;;
Darwin-x86_64) rid=osx-x64 ;;
*) echo "cpython-tests: no runtime id for $(uname -s)-$(uname -m)" >&2; exit 1 ;;
esac
dotnet publish "$root/src/CsPython.Cli" -c Release -r "$rid" -p:PublishAot=true -o "$work/bin" -v quiet -nologo >/dev/null
bin="$work/bin/cspython"

rm -rf "$out"
mkdir -p "$out"
if [ $# -gt 0 ]; then
	printf '%s\n' "$@" > "$work/tests.txt"
else
	# A test is a test_*.py file or a test_* package; other test_* entries are the tests' data.
	(cd "$lib/test" && for e in test_*; do
		if [ -d "$e" ]; then echo "$e"; else case "$e" in *.py) echo "${e%.py}" ;; esac; fi
	done) | LC_ALL=C sort -u > "$work/tests.txt"
fi

# one TEST: the test file in a process and a temporary directory of its own.
one() {
	local t=$1 tmp code start
	tmp=$(mktemp -d "$work/tmp.XXXXXX")
	start=$(date +%s)
	code=0
	timeout "$TIMEOUT" "$bin" "$work/run.py" "$lib" "$tmp" "$t" > "$out/$t.log" 2>&1 < /dev/null || code=$?
	printf '%s\t%s\t%s\n' "$t" "$code" "$(( $(date +%s) - start ))" > "$out/$t.status"
	chmod -R u+rwx "$tmp" 2>/dev/null || true
	rm -rf "$tmp"
}
export -f one
export work lib out bin TIMEOUT
xargs -P "$JOBS" -I{} bash -c 'one "$1"' _ {} < "$work/tests.txt"

python3 - "$out" "$work/tests.txt" <<'PY'
import collections, os, re, sys
out, tests = sys.argv[1], [l.strip() for l in open(sys.argv[2]) if l.strip()]
num = lambda s: int(s.replace(',', '')) if s else 0
rows, kinds, run, failed, skipped = [], collections.defaultdict(list), 0, 0, 0
for t in tests:
    _, code, secs = open(os.path.join(out, t + '.status')).read().split('\t')
    log = open(os.path.join(out, t + '.log'), errors='replace').read()
    m = re.search(r'^Result: (.*)$', log, re.M)
    if int(code) == 124:
        kind = 'timeout'
    elif not m:
        kind = 'crash (exit %s)' % code
    else:
        kind = m.group(1).strip().lower()
    c = re.search(r'^Total tests: (.*)$', log, re.M)
    counts = dict(kv.split('=') for kv in c.group(1).split()) if c else {}
    run += num(counts.get('run')); skipped += num(counts.get('skipped'))
    failed += num(counts.get('failures')) + num(counts.get('errors'))
    kinds[kind].append(t)
    rows.append((t, kind, counts.get('run', '0'), counts.get('failures', '0'), counts.get('skipped', '0'), secs.strip()))
with open(os.path.join(out, 'results.tsv'), 'w') as f:
    f.write('test\tresult\trun\tfailures\tskipped\tseconds\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print('cpython-tests: %d test files, %d tests run, %d failed, %d skipped' % (len(tests), run, failed, skipped))
for kind in sorted(kinds, key=lambda k: (k != 'success', k)):
    names = kinds[kind]
    print('  %-22s %4d%s' % (kind, len(names), '' if kind == 'success' else '  ' + ' '.join(names)))
PY
