using CsPython;

// The python command: a thin wrapper around PythonCli, which a program can also embed.
using var stdin = Console.OpenStandardInput();
using var stdout = Console.OpenStandardOutput();
using var stderr = Console.OpenStandardError();
return PythonCli.Run([Environment.GetCommandLineArgs()[0], .. args], stdin, stdout, stderr, interactive: !Console.IsInputRedirected);
