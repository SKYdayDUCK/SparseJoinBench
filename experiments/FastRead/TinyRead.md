# 单块快照的重复读取

在仓库根目录使用已生成的 `small.bin` 运行单块对照。

```text
dotnet run -c Release --project experiments/FastRead -- .bench/native-input/small.bin 128 single
```

`Fast_single` 与 `bulk` 使用相同的批量导入方式和 65,536 个实体槽位的块大小。仅当快照恰好有一个块时，才可以预先获取这个块，跳过线程组和分块调度。以下示例使用快照及其三个整数列句柄。

```csharp
if (snapshot.BlockCount != 1)
    throw new InvalidOperationException("需要单块快照。");
var block = snapshot.GetBlock(0);
long Read() => Int32Wide.Checksum(block, a, b, c);
```

获取块的时间计入构建耗时。每次调用 `Read()` 都重新遍历全部匹配行并计算三列校验和。切换到新快照时需重新检查块数并获取块。即使只有一个块非空，包含多个块的快照也会被 `single` 拒绝，可改用 `bulk`。
