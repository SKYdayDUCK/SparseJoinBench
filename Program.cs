using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
switch (args)
{
    case ["--verify"]:
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription} | {RuntimeInformation.ProcessArchitecture} | {RuntimeInformation.OSDescription}");
        Checks.Run();
        Console.WriteLine("边界校验通过。");
        break;
    case ["--generate", var directory]:
        try
        {
            ScaleBench.Generate(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"生成失败，{error.Message}");
            Environment.ExitCode = 1;
        }
        break;
    case ["--run", var path, var count] when ScaleBench.TryIterations(count, out int iterations):
        var (universe, x, y, z) = ScaleBench.Read(path);
        long start = Stopwatch.GetTimestamp();
        var snapshot = new JoinSnapshot(universe, x, y, z);
        long build = Stopwatch.GetTimestamp() - start;
        ScaleBench.Measure("SparseJoinBench", build, snapshot.Count, iterations, snapshot.Query);
        break;
    default:
        Console.Error.WriteLine("用法：SparseJoinBench --verify | --generate <directory> | --run <file.bin> <iterations:1..4096>");
        Environment.ExitCode = 2;
        break;
}
