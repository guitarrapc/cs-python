// Conway's Game of Life, run by Python: the board is a set of live cells, a generation is a
// Counter of neighbors and a set comprehension. Yellow cells are alive at generation 150;
// the purple shows how often a cell has been. C# gets the bytes and saves them.
using CsPython;

using var py = new Python();

var res = py.Eval("""
    import random, struct
    from collections import Counter

    W, H, S = 200, 125, 4
    random.seed(2026)
    live = {(x, y) for x in range(W) for y in range(H) if random.random() < 0.3}
    heat = Counter()

    def step(live):
        near = Counter(((x + dx) % W, (y + dy) % H) for x, y in live
                       for dx in (-1, 0, 1) for dy in (-1, 0, 1) if dx or dy)
        return {c for c, n in near.items() if n == 3 or n == 2 and c in live}

    for _ in range(150):
        live = step(live)
        heat.update(live)

    def bgr(c):
        if c in live:
            return bytes((120, 235, 255))
        h = min(heat[c] / 30, 1)
        return bytes((int(48 + 150 * h), int(18 + 40 * h), int(22 + 120 * h)))

    data = b"".join(b"".join(bgr((x, y)) * S for x in range(W)) * S for y in range(H))
    struct.pack("<2sIIIIiiHHIIiiII", b"BM", 54 + len(data), 0, 54,
                40, W * S, H * S, 1, 24, 0, len(data), 2835, 2835, 0, 0) + data
    """).ThrowIfError();

File.WriteAllBytes("life.bmp", res.Value.As<BytesValue>().Span);
Console.WriteLine($"wrote {Path.GetFullPath("life.bmp")}");
