# Samples

Programs that leave the work to Python and take the result in C#. Each draws a picture with the
standard library alone and returns it as `bytes`, which C# writes to a BMP file.

```sh
dotnet run -c Release --project samples/Mandelbrot
dotnet run -c Release --project samples/GameOfLife
```

| | |
| --- | --- |
| [Mandelbrot](Mandelbrot/Program.cs): complex numbers and a comprehension over the pixels | [GameOfLife](GameOfLife/Program.cs): a set of live cells, a `Counter` of neighbors |
| ![The Mandelbrot set](Mandelbrot/mandelbrot.png) | ![Game of Life, generation 150](GameOfLife/life.png) |

The pictures are BMP because this build of CPython has no `zlib`, which PNG needs.
