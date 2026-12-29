# 单写者直接读取与快照读取对照

在仓库根目录运行。指定支持 `live` 参数的候选 `Mutation.dll` 绝对路径，同目录须有配套的 `SparseJoin.dll`。另外三个参数指向按动态更新协议输出的独立可执行程序。脚本不构建或修改被测程序，输出目录必须尚不存在。

~~~powershell
python experiments/Mutation/owner.py --dll (Resolve-Path ./candidate/Mutation.dll).Path --bevy ./bin/bevy.exe --entt ./bin/entt.exe --flecs ./bin/flecs.exe --out ./results/owner
~~~

Full 和 Live 使用同一 DLL，分别传入 `full 256` 和 `full 256 live`。两者均刷新快照，按 256 个 ID 分块，每次读取完整遍历匹配行。Full 从上一步快照取更新前的值，Live 由单写者直接读取当前世界。每一步内写入的 32 个 ID 互不重复，步骤之间完成刷新，故两种取值方式在本序列中等价。若同一步多次修改同一 ID，直接读取可能看见本步此前的写入。

每轮顺序启动五个进程，前五轮均衡轮换，后五轮逐轮反转对应顺序。每种程序在每个位置各出现两次。`config.json` 保存轮次顺序、实验参数、两个 DLL 和三个外部程序的 SHA-256，不写入程序路径。

- `raw.csv` 保留每进程 48 行。沿用 [run.py](run.py) 的独立参考值和计时校验，两种 DLL 调用的输出均按 Full 校验，表中按命令区分。每步三批分别读取 1、8、64 次，重复列出的写入和刷新时间只计一次。
- `summary.csv` 排除第 0～3 步预热，按事件统计累计读取 1、9、73 次时的写入、刷新、累计读取和总耗时。总耗时先逐步相加，再与各分项分别取进程内三个周期的中位数，最后取十轮中位数，单位为微秒。
- `processes.csv` 使用 [process_metrics.py](../FastRead/process_metrics.py) 记录从启动到退出的墙钟毫秒、用户及内核 CPU 总毫秒、峰值驻留字节数。Windows 取峰值工作集，Linux 和 macOS 取峰值 RSS。整进程指标包含建库、预热和输出。
