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
        ScaleBench.Generate(directory);
        break;
    case ["--run", var path]:
        ScaleBench.Run(path);
        break;
    default:
        Console.Error.WriteLine("用法：SparseJoinBench --verify | --generate <directory> | --run <file.bin>");
        Environment.ExitCode = 2;
        break;
}
