# 通用 Native AOT 的标量循环配对实验

用相同发布参数比较旧版 A 与新版 B，观察四路累加改动对通用 Native AOT 的影响。需确保两份源码仅有待测差异，并保存各自提交号。发布回执能绑定产物及参数，无法单独证明源码差异或实际执行的机器指令。

在各自源码目录用同一 SDK 运行 `compare_publish.py`，保存该次输出的 `publish-manifest.json` 和控制台打印的发布目录中 `aot` 子目录的 FastRead。用 Python 3.9+ 在仓库根目录运行以下命令。示例假定两套产物及清单已分别放在 `.bench/old` 和 `.bench/new` 下。Linux、macOS 应使用本平台的无扩展名可执行文件。

```powershell
python experiments/FastRead/paired_publish.py `
  --input ../SparseJoinEvolution/input `
  --baseline .bench/old/aot/FastRead.exe `
  --candidate .bench/new/aot/FastRead.exe `
  --baseline-manifest .bench/old/publish-manifest.json `
  --candidate-manifest .bench/new/publish-manifest.json `
  --out results/revision/paired-publish
```

输出目录必须尚未存在。脚本核对两份回执中通用 `aot` 项的可执行文件 SHA256，要求两端 RID、TFM、SDK、运行时版本和发布参数相同，并与本机平台和 `compare_publish.py` 的通用参数匹配。拒绝相同二进制和指定专用指令集的产物。只读取 small.bin、random.bin，使用仓库 `results/frameworks` 的 SHA256SUMS 与独立 reference.csv 校验输入、每批命中及校验和。

每个场景八对进程，按 AB、BA 交替，相邻两对后交换场景先后顺序。每次均运行 `bulk 16 8192`，每进程 15 个正式批次，small 每批 128 次、random 每批 1 次。全部验证成功后再发布结果目录。

| 文件 | 内容 |
|---|---|
| config.json | 两端可执行文件和清单哈希、公共发布参数、输入摘要、参考值与批量 |
| samples.csv | 480 个原始批次，含配对编号、场景内执行次序、纳秒耗时和校验和 |
| metrics.csv | 32 个进程各自的墙钟毫秒、CPU 毫秒、峰值字节、建库毫秒、单次读取中位数和 P90 微秒 |
| summary.csv | 每场景每指标一行，共 12 行，含两端中位数、配对比值中位数和胜负计数 |

每个批次耗时除以查询次数后排序，第 8 项为读取中位数，第 14 项为 P90。各项指标均越小越好。先在同一场景、同一对内计算 B/A，再对有效比值取中位数，低于 1 表示新版较小。严格较小才计胜，相同计平。任一侧为零的配对保留在两端原始中位数中，记为 unresolved，排除在比值和胜负之外。Windows 短进程 CPU 计时可能为零。进程总耗时含启动、读入和输出，峰值内存为 Windows 工作集或 Unix RSS。单次读取用批内均摊值，无法从中分离独立标量内核的耗时。
