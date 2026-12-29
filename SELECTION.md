# 如何选出十个对照项目

[通用库复测](PAPER.md) · [原实验](COMPARISON.md) · [依赖版本和构建命令](BENCHMARKS.md)

## 候选范围

2026 年 12 月 29 日，使用 GitHub 的仓库搜索，按累计 Star 数降序读取每个查询的前 100 个结果，对仓库去重。下表列出两组查询入口。GitHub 返回实时数据，项目更名、搜索索引变化和新增 Star 都可能改变后来复查的顺序。

| 检索条件 | 全部年份 | 近两年创建 |
|---|---|---|
| `topic:ecs` | [按 Star 排序](https://api.github.com/search/repositories?q=topic%3Aecs&sort=stars&order=desc&per_page=100) | [加上创建日期条件](https://api.github.com/search/repositories?q=topic%3Aecs%20created%3A%3E%3D2024-12-29&sort=stars&order=desc&per_page=100) |
| `topic:entity-component-system` | [按 Star 排序](https://api.github.com/search/repositories?q=topic%3Aentity-component-system&sort=stars&order=desc&per_page=100) | [加上创建日期条件](https://api.github.com/search/repositories?q=topic%3Aentity-component-system%20created%3A%3E%3D2024-12-29&sort=stars&order=desc&per_page=100) |
| `"entity component system"` | [按 Star 排序](https://api.github.com/search/repositories?q=%22entity%20component%20system%22&sort=stars&order=desc&per_page=100) | [加上创建日期条件](https://api.github.com/search/repositories?q=%22entity%20component%20system%22%20created%3A%3E%3D2024-12-29&sort=stars&order=desc&per_page=100) |
| `ecs in:name,description` | [按 Star 排序](https://api.github.com/search/repositories?q=ecs%20in%3Aname%2Cdescription&sort=stars&order=desc&per_page=100) | [加上创建日期条件](https://api.github.com/search/repositories?q=ecs%20in%3Aname%2Cdescription%20created%3A%3E%3D2024-12-29&sort=stars&order=desc&per_page=100) |

筛选时保留能在独立程序里创建实体、添加组件并执行多组件查询的通用游戏 ECS。引擎内的库如果提供独立发行包，也纳入候选。例如 [Bevy ECS 明确支持独立使用](https://github.com/bevyengine/bevy/tree/main/crates/bevy_ecs)，测试直接依赖 `bevy_ecs`。Star 数属于整个 GitHub 仓库，包含引擎其他模块带来的关注。

从符合条件的候选中取累计 Star 数最高的六个。再将仓库创建日期限定在 2024-12-29 至 2026-12-29，按累计 Star 数取前四个，遇到前一组项目就跳过并顺延。仓库创建日期可由 [GitHub 仓库元数据](https://api.github.com/repos/mlange-42/ark)中的 `created_at` 复查。这个日期能区分新旧仓库，无法确定作者首次开发或发布某种算法的日期。

## 本次名单

| 分组与次序 | 仓库 | 创建日期 | 累计 Star |
|---|---|---|---:|
| 历年 1 | [bevyengine/bevy](https://github.com/bevyengine/bevy) | 2020-01-18 | 50,981 |
| 历年 2 | [skypjack/entt](https://github.com/skypjack/entt) | 2017-03-27 | 13,349 |
| 历年 3 | [SanderMertens/flecs](https://github.com/SanderMertens/flecs) | 2018-08-26 | 8,925 |
| 历年 4 | [sschmid/Entitas](https://github.com/sschmid/Entitas) | 2014-03-18 | 7,680 |
| 历年 5 | [amethyst/specs](https://github.com/amethyst/specs) | 2016-04-06 | 2,616 |
| 历年 6 | [alecthomas/entityx](https://github.com/alecthomas/entityx) | 2012-10-24 | 2,343 |
| 近两年 1 | [mlange-42/ark](https://github.com/mlange-42/ark) | 2025-02-18 | 315 |
| 近两年 2 | [typeonce-dev/ritmo](https://github.com/typeonce-dev/ritmo) | 2026-03-28 | 217 |
| 近两年 3 | [itsBuggingMe/Frent](https://github.com/itsBuggingMe/Frent) | 2024-12-30 | 187 |
| 近两年 4 | [kjkrol/goke](https://github.com/kjkrol/goke) | 2026-01-10 | 104 |

两组没有重复项目。排名只覆盖上述检索能找到、且经核对可独立使用的项目。仓库关注度用来决定样本，查询性能由单独的实测结果给出。

## 排名边界与排除理由

- 历年组第六名 EntityX 为 2,343 Star。[Arch](https://github.com/genaray/Arch) 为 1,903，[Legion](https://github.com/amethyst/legion) 为 1,726，未进入前六。旧对照中的 [Shipyard](https://github.com/leudz/shipyard) 为 902，保留在[旧版实验记录](https://github.com/SKYdayDUCK/SparseJoinBench/tree/278af84fc29315171edbe10cd7a5c9c362ba188a)。
- [Unity ECS 示例](https://github.com/Unity-Technologies/EntityComponentSystemSamples)和 [ECS FAQ](https://github.com/SanderMertens/ecs-faq)分别提供示例工程和技术资料。云计算中的容器服务也使用缩写 ECS。这些搜索结果均不提供本实验需要的独立实现。
- 近两年组单独排序。[Estella](https://github.com/esengine/estella/blob/master/docs/ARCHITECTURE.md) 的架构中包含 ECS，筛选时未能确认它提供可独立安装的 ECS 包。[Luth](https://github.com/Hekbas/Luth/blob/main/docs/development/arch/scene-ecs.md) 的实体组件系统基于 EnTT，已由历年组覆盖。使用某一库的示例游戏也不重复计入。
