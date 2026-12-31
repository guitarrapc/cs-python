using System.Text;
using Xunit;

namespace CsPython.Tests;

/// <summary>The python command: -c and file modes, sys.argv, stdin, exit codes and usage errors.</summary>
public class CliTests
{
    private static (int Code, string Out, string Err) Run(string stdin, params string[] args)
    {
        var output = new MemoryStream();
        var error = new MemoryStream();
        int code = PythonCli.Run(["python", .. args], new MemoryStream(Encoding.UTF8.GetBytes(stdin)), output, error);
        return (code, Encoding.UTF8.GetString(output.ToArray()), Encoding.UTF8.GetString(error.ToArray()));
    }

    /// <summary>The command reads the standard library from memory, mounted on the host's file system: it unpacks nothing.</summary>
    [Fact]
    public void TheStandardLibraryIsMountedNotUnpacked()
    {
        var (code, stdout, stderr) = Run("", "-c",
            "import os, json, encodings\nprint(json.__file__, os.path.isdir('/cspython-stdlib/encodings'), os.path.exists(os.getcwd()))");
        Assert.True(code == 0, stderr);
        Assert.Equal("/cspython-stdlib/json/__init__.py True True", stdout.Trim());
        var config = PythonCli.HostConfig();
        Assert.Equal(PythonFileSystem.StdlibMount, config.StdlibDir);
        Assert.IsType<Wasm2Cs.Wasi.MemoryFileSystem>(config.StdlibFileSystem);
        Assert.Throws<ArgumentException>(() => new Python(new PythonConfig { StdlibFileSystem = PythonFileSystem.NewStdlibMemory() }));
    }

    [Fact]
    public void DashC()
    {
        var (code, output, error) = Run("", "-c", "print(1+1)");
        Assert.True(code == 0, error);
        Assert.Equal("2", output.Trim());
    }

    [Fact]
    public void DashCNoSpace()
    {
        var (code, output, _) = Run("", "-cprint(6*7)");
        Assert.Equal(0, code);
        Assert.Equal("42", output.Trim());
    }

    [Fact]
    public void DashCRunsInMainModule()
    {
        var (code, output, _) = Run("", "-c", "print(__name__)");
        Assert.Equal(0, code);
        Assert.Equal("__main__", output.Trim());
    }

    [Fact]
    public void DashCArgv()
    {
        var (code, output, error) = Run("", "-c", "import sys; print(sys.argv)", "foo", "bar");
        Assert.True(code == 0, error);
        Assert.Equal("['-c', 'foo', 'bar']", output.Trim());
    }

    [Fact]
    public void Stdin()
    {
        var (code, output, error) = Run("hello\n", "-c", "import sys; print(sys.stdin.read().strip().upper())");
        Assert.True(code == 0, error);
        Assert.Equal("HELLO", output.Trim());
    }

    [Fact]
    public void SysExitStatus()
    {
        var (code, output, _) = Run("", "-c", "import sys; print('before'); sys.exit(3)");
        Assert.Equal(3, code);
        Assert.Equal("before", output.Trim());
    }

    private static string WriteScript(string dir, string name, string source)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, source);
        return path;
    }

    [Fact]
    public void RunFile()
    {
        string dir = Directory.CreateTempSubdirectory("cs-python-cli-").FullName;
        try
        {
            string path = WriteScript(dir, "prog.py", """
                import sys
                print("name", __name__)
                print("argv", sys.argv)
                if __name__ == "__main__":
                    print("total", sum(int(x) for x in sys.argv[1:]))
                """);
            var (code, output, error) = Run("", path, "3", "4", "5");
            Assert.True(code == 0, error);
            Assert.Contains("name __main__", output);
            Assert.Contains("argv ['" + PythonFileSystem.GuestPath(path) + "', '3', '4', '5']", output);
            Assert.Contains("total 12", output);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RunFileException()
    {
        string dir = Directory.CreateTempSubdirectory("cs-python-cli-").FullName;
        try
        {
            string path = WriteScript(dir, "boom.py", "\nx = 1\nraise RuntimeError(\"oops\")\n");
            var (code, _, error) = Run("", path);
            Assert.Equal(1, code);
            Assert.Contains("RuntimeError: oops", error);
            // The traceback names the script file.
            Assert.Contains(PythonFileSystem.GuestPath(path), error);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RunFileNotFound()
    {
        var (code, _, error) = Run("", Path.Combine(Path.GetTempPath(), "cs-python-no-such-dir", "nope.py"));
        Assert.Equal(2, code);
        Assert.Contains("can't open file", error);
    }

    [Fact]
    public void Exception()
    {
        var (code, _, error) = Run("", "-c", "raise ValueError('boom')");
        Assert.Equal(1, code);
        Assert.Contains("ValueError: boom", error);
    }

    [Fact]
    public void DashM()
    {
        var (code, output, error) = Run("{\"a\": [1, 2]}", "-m", "json.tool", "--compact");
        Assert.True(code == 0, error);
        Assert.Equal("{\"a\":[1,2]}", output.Trim());

        (code, output, error) = Run("", "-m", "timeit", "-n", "1", "-r", "1", "pass");
        Assert.True(code == 0, error);
        Assert.Contains("loop", output);

        (code, _, error) = Run("", "-m", "no_such_module");
        Assert.Equal(1, code);
        Assert.Contains("No module named no_such_module", error);
    }

    [Fact]
    public void DashMArgvAndMainModule()
    {
        string dir = Directory.CreateTempSubdirectory("cs-python-cli-").FullName;
        string before = Environment.CurrentDirectory;
        try
        {
            File.WriteAllText(Path.Combine(dir, "mymod.py"), "import sys\nprint(__name__, sys.argv[1:], sys.argv[0].endswith('mymod.py'))\n");
            File.WriteAllText(Path.Combine(dir, "data.txt"), "relative");
            Environment.CurrentDirectory = dir;
            var (code, output, error) = Run("", "-m", "mymod", "a", "b");
            Assert.True(code == 0, error);
            Assert.Equal("__main__ ['a', 'b'] True", output.Trim());

            // The program starts in the command's directory: relative paths are the host's.
            (code, output, error) = Run("", "-c", "import os; print(open('data.txt').read(), os.path.basename(os.getcwd()) == '" + Path.GetFileName(dir) + "')");
            Assert.True(code == 0, error);
            Assert.Equal("relative True", output.Trim());
        }
        finally
        {
            Environment.CurrentDirectory = before;
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(new string[0], "['']")]
    [InlineData(new[] { "-", "x" }, "['-', 'x']")]
    public void ProgramOnStdin(string[] args, string argv)
    {
        var (code, output, error) = Run("import sys\nprint(__name__, sys.argv)\nsys.exit(4)\n", args);
        Assert.True(code == 4, error);
        Assert.Equal("__main__ " + argv, output.Trim());
    }

    [Fact]
    public void Interactive()
    {
        var output = new MemoryStream();
        var error = new MemoryStream();
        string session = "x = 20\nx + 1\ndef f(n):\n    return n * 2\n\nf(x)\n1/0\nprint('still here')\n";
        int code = PythonCli.Run(["python"], new MemoryStream(Encoding.UTF8.GetBytes(session)), output, error, interactive: true);
        string text = Encoding.UTF8.GetString(output.ToArray()), err = Encoding.UTF8.GetString(error.ToArray());
        Assert.True(code == 0, err);
        Assert.Contains(">>> ", text + err);
        Assert.Contains("21\n", text);
        Assert.Contains("40\n", text);
        Assert.Contains("still here", text);
        Assert.Contains("ZeroDivisionError", err);
        Assert.Contains("Python 3.14.6", err);

        output = new MemoryStream();
        code = PythonCli.Run(["python"], new MemoryStream(Encoding.UTF8.GetBytes("import sys\nsys.exit(7)\n")), output, error, interactive: true);
        Assert.Equal(7, code);
    }

    [Fact]
    public void Version()
    {
        var (code, output, _) = Run("", "-V");
        Assert.Equal(0, code);
        Assert.Equal("Python 3.14.6", output.Trim());
    }

    [Fact]
    public void UsageErrors()
    {
        Assert.Equal(2, Run("", "-c").Code);
        Assert.Equal(2, Run("", "-m").Code);
        Assert.Equal(2, Run("", "-x").Code);
    }
}
