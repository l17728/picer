# 冲突人脸复核

在「高相似疑难人脸 · 待确认」列表中选择固定分组「冲突人脸」。自动归类提出与人工标注不同的人物时，人脸保留当前归属，单独进入该组。每张卡片显示人工标注与模型建议，各有一个「是」。确认任一选项后，所选人物成为人工归属，该人脸退出冲突队列，后续匹配跳过它的推荐复核，仍可把它作为该人物的已确认样本。

冲突复核使用现有的人脸分类写入接口和 Ctrl+Z 撤销回执。更新前在事务中验证当前人工归属和模型建议；过期卡片提示刷新。撤销恢复之前的归属和冲突状态。冲突记录沿用人脸更正记录，锁定状态随人脸人工归属的同步编辑传播，数据库结构版本保持 94。

源码提交 `71896c0`，测试数据修订 `bc90053`。整套解决方案严格 Debug 构建 0 警告、0 错误。核心专项 5 项通过，覆盖模型产生冲突、两种选择、重新运行模型、撤销及账号服务写入和回读。桌面专项 3 项通过，包含分组选择、单张复核、保留分组焦点和撤销。

Windows x64 自包含 Release 1.6.5 位于 `G:\picer\artifacts\face-conflicts-20261215\gui\Picer.App.exe`，SHA-256 为 `95849A7A2BA0810DC49728F35424E6421D5B3DFDD03702EB92470924823721F0`。同目录 DLL 的 SHA-256 为 `F0A4AC8F34E5446AEAF5873BFB34C68B6326039442A540E445ACBC8F1368AD1F`。

隔离启动确认窗口响应、包内运行时和正常退出，结果位于构建根目录 `smoke/package-smoke-3920841f7b5f473f83bbff8c8c1fcf93/result.json`。Linux x64 自包含 IndexService 位于 `G:\picer\artifacts\face-conflicts-20261215\server\20261215T042636598Z\publish\Picer.IndexService`，SHA-256 为 `1f9fbb701b1dd669adf040899a030496dcf0a26a643f8da78ff07f528f847a5d`。对应部署包 `picer-index-20261215T042636598Z.zip` 的 SHA-256 为 `fa8e0ccb4109f214816a9b733a4315efd9398305bc8d9de9fba5754eaf50fcf5`。

生产启用需配套更新 IndexService 和需要同步冲突复核状态的 GUI。此前的人脸人工编辑沿用既有表示；携带冲突复核标志的编辑需要新版客户端。

## 生产验收

生产 IndexService 部署 `20261215T042636598Z`，健康检查和远程构建标识均通过。5 个数据库的停写快照及旧可执行文件位于 `/opt/picer-index.backup-20261215T042636598Z`。首次尝试因磁盘预留不足在备份预检中停止，旧版服务自动恢复。将旧部署备份无损压缩为 `/opt/picer-index.backup-20261214T114844082Z.tar.gz`，逐文件与原目录比对通过后腾出空间。压缩包的 SHA-256 为 `25420aab82cd74f7cf99b90f71ecdba0c3fb7de6e54c54f74885b1756c37b7f9`。

原分类作业续跑，三路配置及 10,000 次调用上限已复查，Relay 在线 1 台。部署后任务从成功 1,781 项继续到 1,788 项，失败 32 项，调用 3,216 次。重启后的运行中数量可包含尚未到期的旧租约。

本机 GUI 正常切换到上述 Release，G 盘与开始菜单入口已更新，旧快捷方式备份在构建根目录 `shortcuts-before`。通过生产 UI Automation 核实「待确认推荐组」中显示「冲突人脸 · 0 张」，窗口响应正常。两种确认和撤销的写入路径已用隔离索引验证，生产验收未写入测试归属。

## 离线安装候选

从 `b34f13a` 的干净工作区构建 Windows x64 自包含 Release 1.6.5，包含已上线的人物页优化、冲突人脸和分类撤销。构建根目录为 `G:\picer\artifacts\face-conflicts-offline-20261215`。

| 文件 | SHA-256 |
| --- | --- |
| `installers/Picer-v1.6.5-win-x64-setup.exe` | `efcdb996d4ad744dfa0d8464884d58292510847cbd7228d4bea3d9f59eef2615` |
| `installers/Picer.MediaAgent-v1.6.5-win-x64-setup.exe` | `b28845873d60db6ebebffaa77e62f6cfd496760010e09d9c6b0ef236a788304f` |
| `payload/Picer.App.dll` | `7c9e91d3e02d1f69cedbd90e6d9741bc4a8e47b44c4c29f305169f63d44612df` |
| `payload/media-agent/Picer.MediaAgent.dll` | `f7f9b3ee576efcb07385a49a0a1f8384207ee37592d39a2190d4891d49850f5e` |
| `index/Picer.IndexService.exe` | `5af38267ad835e5841c877f32fe59e79a0eccf663fc8b1b3cddb358526a565f9` |

两个安装包均通过隔离安装、重复升级、卸载、用户数据保留及内置 FFmpeg、FFprobe 验证。GUI 使用安装目录内的 `coreclr.dll`，窗口持续响应后正常退出。验证记录位于构建根目录 `installer-validation/877c3d0e045248119564779a84a11412/result.json`。安装验证工具已增加可设置的冷启动等待时限，并在窗口持续响应后判定启动通过。本轮本机验证使用 360 秒上限。

较早启动的完整普通核心回归使用源码 `ee465d2`，1,389 项中通过 1,387 项，耗时 3 小时 3 分。账号人脸确认曾超时，索引修复测试在清理临时库时遇到 Windows 共享锁。索引修复测试清理增加了仅针对共享锁和锁冲突的有限重试。用当前代码复跑两组专项，共 9 项通过。首轮日志位于 `artifacts/test-logs/picer-tests-20261215-111542.out.log`，复跑结果位于 `artifacts/relay-playback-followup-20261215/remaining-core-failures.trx`。当前安装包处于本地发布候选，尚未创建发行标签。

## 完整桌面回归及定向复跑

源码 `dad6c92` 的 Debug 严格构建为 0 警告、0 错误，普通桌面回归 186 项中通过 182 项，4 项因超时失败。分类焦点用例在 `7a157b8` 给各步骤独立计时后，所在测试类定向复跑 2/2 通过。使用原测试构建定向复跑账户同步和浏览分页，4/4 通过，覆盖其余三个超时用例。完整桌面回归结果保留首轮计数。下一批普通核心回归仍在运行。构建日志和三个桌面 TRX 保存在 `G:\picer\artifacts\full-regression-dad6c92`。

同一源码的完整普通核心回归已结束，1,391 项中首轮通过 1,390 项。云视觉并发用例 `ConcurrentAnalysisOverlapsDistinctContentButReusesSameContent` 首轮等待超时，使用原构建定向复跑 1/1 通过。证据为同目录的 `Picer.Tests.trx` 和 `core-timeout-rerun.trx`。

## 2026-12-18 状态补注

后续已加入[冲突负样本回馈](FACE_CONFLICT_NEGATIVE_FEEDBACK_2026-12-18.md)，并修复[旧快照刷回](LIVE_PEOPLE_REVIEW_2026-12-18.md)和[精确副本重复入队](FACE_SOURCE_REVIEW_2026-12-18.md)。
