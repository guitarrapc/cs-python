// The Mandelbrot set, drawn by Python: complex numbers, a comprehension over the pixels,
// colorsys for the colors and struct for the BMP header. C# gets the bytes and saves them.
using CsPython;

using var py = new Python();

var res = py.Eval("""
    import struct, colorsys, math

    W, H, N = 800, 500, 120

    def pixel(x, y):
        c = complex(-2.3 + 3.4 * x / W, -1.06 + 2.12 * y / H)
        z = 0j
        for i in range(N):
            z = z * z + c
            if abs(z) > 4:
                t = ((i + 1 - math.log2(math.log(abs(z)))) / N) ** 0.5
                r, g, b = colorsys.hsv_to_rgb(0.65 + 0.55 * t, 0.8, min(1, 0.12 + 1.9 * t))
                return bytes((int(b * 255), int(g * 255), int(r * 255)))
        return bytes(3)

    data = b"".join(pixel(x, y) for y in range(H) for x in range(W))
    struct.pack("<2sIIIIiiHHIIiiII", b"BM", 54 + len(data), 0, 54,
                40, W, H, 1, 24, 0, len(data), 2835, 2835, 0, 0) + data
    """).ThrowIfError();

File.WriteAllBytes("mandelbrot.bmp", res.Value.As<BytesValue>().Span);
Console.WriteLine($"wrote {Path.GetFullPath("mandelbrot.bmp")}");
