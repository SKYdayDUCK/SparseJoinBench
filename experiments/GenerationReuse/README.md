# 实体编号复用对代数表的影响

`GenerationReuse` 不创建组件和快照。每个进程先用 16,384 个实体、16 个块预热，再在单线程上创建 1,048,576 个实体，块宽 256。`flat` 在创建时分配连续代数表，`paged` 仅在一个块首次复用实体编号时分配独立页。

每轮分别选择 0、1、64、512、2,048、3,840、4,096 个块。每个选中块只重建一个实体，两遍都重建同一编号。选择 k 个块时，目标序号 i 从 0 到 k−1。块号取 `floor(i × 4096 / k)`，块内偏移为 `(73 × i) % 256`。当 k 为零时不执行重建。每遍核对旧句柄失效、当前句柄存活和相邻实体代数不变。

最后按固定伪随机排列遍历所有编号一次，逐一调用 `GetEntity` 和 `IsAlive`，统计存活数与代数和。排列和目标在计时前生成，读写计时都不含事后断言。实体数为 N 时，两遍结束后应有 N 个实体存活，版本为 N + 4k，代数和为 N + 2k。分页首遍检查至少分配 k × 256 × 4 字节，不假定对象头的大小。

## 复现

以下命令在仓库根目录用 Bash 执行。ARM64 Linux 使用 `linux-arm64`。Windows x64 使用 `win-x64` 和 `GenerationReuse.exe`。

~~~bash
RID=linux-x64
dotnet publish experiments/GenerationReuse/GenerationReuse.csproj -c Release -f net8.0 -r "$RID" --self-contained true -p:RuntimeFrameworkVersion=8.0.34 -p:PublishAot=true -p:IlcInstructionSet=native -o .bench/reuse-id-native
python3 -B experiments/GenerationReuse/run.py --exe .bench/reuse-id-native/GenerationReuse --out .bench/generation-reuse
python3 -B experiments/GenerationReuse/run.py --verify .bench/generation-reuse
~~~

十轮测试轮换起始级别，每个级别两种配置各先执行五次。七个级别在十轮中出现的起始位置不完全均衡。检查 140 条进程记录和 56 行汇总。分别记录各阶段的纳秒数与当前线程托管分配字节数。配对差为同轮同级别的分页值减连续值，负值计为分页较低。很短的操作可能记为零。

[实验结果](../../results/GENERATION_REUSE.md)列出了两次重建和全覆盖读取的开销。[动态实验](../Mutation/dense.md#实体代数按需分页)另测建库、完整查询和进程峰值。

## 固定重建 4,096 个编号

第一组每触及一个新块就多重建一个实体。下面固定每遍的重建数量，分别触及 16、64、256、1,024、2,048、4,096 个块。

~~~bash
python3 -B experiments/GenerationReuse/run.py --fixed-count --exe .bench/reuse-id-native/GenerationReuse --out .bench/generation-spread
python3 -B experiments/GenerationReuse/run.py --verify .bench/generation-spread
~~~

在 k 个等长编号区间的开头各取连续的 4,096 / k 个编号。16 块时，每个选中块重建 256 个实体。4,096 块时，每个块只重建第一个实体。两遍完成后版本为 1,064,960，代数和为 1,056,768。每遍结束后检查替换实体与未选邻居，读计时结束后逐一核对全部未选编号仍为第一代。

独立执行十二轮，每种模式在每个级别先运行六次。六个级别各先运行两轮，两轮的起始模式相反。核对 144 个进程、48 行分阶段汇总及 `fixed` 标记。`blocks` 表示触及块数，`recreated` 表示每遍重建的编号数。
