using System.Diagnostics;
using CsPython;

// The workloads of go-python's bench module, on CsPython: the median of `runs` timings each,
// after `warmup` untimed ones. Usage: CsPython.Bench [runs] [warmup]
int runs = args.Length > 0 ? int.Parse(args[0]) : 10;
int warmup = args.Length > 1 ? int.Parse(args[1]) : 3;

static double Median(List<double> xs)
{
    xs.Sort();
    return xs.Count % 2 == 1 ? xs[xs.Count / 2] : (xs[xs.Count / 2 - 1] + xs[xs.Count / 2]) / 2;
}

double Measure(Action action)
{
    for (int i = 0; i < warmup; i++) action();
    var times = new List<double>();
    for (int i = 0; i < runs; i++)
    {
        long start = Stopwatch.GetTimestamp();
        action();
        times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
    return Median(times);
}

long first = Stopwatch.GetTimestamp();
using (var cold = new Python()) cold.Eval("1").ThrowIfError();
double firstMs = Stopwatch.GetElapsedTime(first).TotalMilliseconds;

using var p = new Python();
p.Eval("def fib(n):\n    return n if n < 2 else fib(n - 1) + fib(n - 2)").ThrowIfError();

(string Name, double Ms)[] rows =
[
    ("fib(28) (recursive calls)", Measure(() => p.Eval("fib(28)").ThrowIfError())),
    ("sum(range(200000)) (loop)", Measure(() => p.Eval("sum(range(200000))").ThrowIfError())),
    ("interpreter startup (new + Dispose)", Measure(() => { using var q = new Python(); })),
    ("startup and a first Eval", Measure(() => { using var q = new Python(); q.Eval("1").ThrowIfError(); })),
    ("Eval(\"1+1\")", Measure(() => p.Eval("1+1").ThrowIfError())),
];

Console.WriteLine($"first instance in the process: {firstMs:F1} ms");
Console.WriteLine($"median of {runs} runs after {warmup} warm-up runs:");
foreach (var (name, ms) in rows) Console.WriteLine($"  {name,-38} {ms,9:F3} ms");
