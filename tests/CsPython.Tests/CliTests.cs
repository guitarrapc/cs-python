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
    public void UsageErrors()
    {
        Assert.Equal(2, Run("").Code);
        Assert.Equal(2, Run("", "-c").Code);
        Assert.Equal(2, Run("", "-x").Code);
    }
}
