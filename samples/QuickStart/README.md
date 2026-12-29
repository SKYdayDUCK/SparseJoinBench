# 在应用中使用 SparseJoin

以下 PowerShell 命令从仓库根目录执行。QuickStart 用两份战斗快照演示生命值变化，参战总生命值应从 100 变为 65。FastRead 使用同一个库，额外需要一份基准输入。

## 普通 JIT

```powershell
dotnet run -c Release --project samples/QuickStart
dotnet run -c Release --project SparseJoinBench.csproj -- --generate .bench/native-input
dotnet run -c Release --project experiments/FastRead -- .bench/native-input/small.bin 8 bulk 4 8192
```

输入只需生成一次。生成器拒绝覆盖已有文件。FastRead 的参数依次是输入文件、迭代次数（1～4096）、模式（`base`、`wide`、`pool`、`both`、`bulk` 或仅限一个块的 [`single`](../../experiments/FastRead/TinyRead.md)）、可选的工作线程数和每个线程的最少行数。命中数应与同目录的 `reference.csv` 一致，批次校验和为参考值乘以迭代次数后按有符号 64 位整数回绕的结果。

## Native AOT

下面以 Windows x64 为例，需要支持 .NET 8 的 SDK、Visual Studio 的“使用 C++ 的桌面开发”工作负载及 Windows SDK。先按上面的命令生成输入，再发布并直接运行两个可执行文件。

```powershell
dotnet publish samples/QuickStart -c Release -r win-x64 -p:PublishAot=true -o .bench/aot-quick
dotnet publish experiments/FastRead -c Release -r win-x64 -p:PublishAot=true -o .bench/aot-fast
& ./.bench/aot-quick/QuickStart.exe
& ./.bench/aot-fast/FastRead.exe .bench/native-input/small.bin 8 bulk 4 8192
```

启用 `PublishAot` 时，两个应用和引用库默认使用 8.0.34 的运行时、ILCompiler 和 ILLink。需要更新的 .NET 8 补丁版本时，在发布命令中通过 `-p:RuntimeFrameworkVersion=版本号` 为整个引用图指定版本。

默认使用目标平台的基线指令集。若所有部署机器都支持 AVX2，可以在 x64 发布命令后追加 `-p:IlcInstructionSet=avx2`。仅在本机使用时也可追加 `-p:IlcInstructionSet=native`。这些选项会提高对运行机器的指令集要求。
