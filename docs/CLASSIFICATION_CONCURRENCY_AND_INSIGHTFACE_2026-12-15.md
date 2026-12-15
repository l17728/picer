# 生产分类双路上线与 InsightFace 校准

- 源码提交 `5c63deaef411ed2b79cc76324fc1cba27b0d5cf1`。分类预算持久化与并发领取冲突定向回归 2 项通过。
- 生产部署 `20261215T015128987Z` 通过版本和健康检查。五库备份为 `/opt/picer-index.backup-20261215T015128987Z`。
- Linux x64 Release 单文件为 `G:\picer\artifacts\classification-concurrency-20261215\20261215T015128987Z\publish\Picer.IndexService`，SHA-256 `a6373a429e1f2a2862684a6c32dac7be5fb9ca1200488f067b8a78e8aeb3e288`。
- Windows x64 自包含 Release 1.6.5 为 `G:\picer\artifacts\classification-concurrency-20261215\gui\Picer.App.exe`，SHA-256 `84CC2A1BF4F66F9F24C2972A85128773165B0A0FFA1AE239D42D8409F74754E9`。同目录 DLL 的 SHA-256 为 `454585BE2EB6B65C6F79122E10978B91BBD1EF70D07AD80178F2E19B072E407A`。本轮生产变更在服务端，GUI 已构建。

原作业 `d571879e44ee4a2e952478abbcd7bf16` 部署前成功 1,632、失败 29、待处理 6,941、运行中 1，已用 2,923／10,000 次。生产容器核实 `PICER_CLASSIFICATION_CONCURRENCY=2`，本轮显式启用 `PICER_CLASSIFICATION_ENFORCE_CALL_BUDGET=1`。重启后的旧租约消化后，于北京时间 10:01 复查同一作业成功 1,639、失败 29、待处理 6,933、运行中 2，已用 2,935／10,000 次，Relay 在线 1 台。

InsightFace 在现有生产镜像上做只读校准，仅输出汇总指标。模型为 `insightface-arcface`，样本含 4,725 张已确认人脸、8 位人物，6 位达到 20 张不同照片。同人及异人配对各取 200,000 对，现有与推荐阈值均为 0.415，此次配对误识率 10.38%，漏识率 48.32%。没有可用的已有独立测试快照。按来源分组的内部留出检查得到训练 3,684、验证 536、测试 505 个样本，但验证或测试分区缺少可用的正负标签组合。阈值保留 0.415，后续校准需补齐人工核验的异人负样本。

## 生产并发调整至 3 路

北京时间 11:36 按现场要求将 `PICER_CLASSIFICATION_CONCURRENCY` 调为 3，保留 `PICER_CLASSIFICATION_ENFORCE_CALL_BUDGET=1`。沿用已部署的 IndexService 构建。配置回滚副本为 `/etc/systemd/system/picer-index.service.d/93-classification-20261215.conf.before-three-20261215T033607Z`，服务重启后健康检查通过。原作业继续运行，预算仍为 10,000 次，Relay 在线 1 台。切换期间界面「运行中」包含旧进程的有效任务租约，领取逻辑会在最长 6 分钟后回收过期租约。

旧租约消化后从生产数据库只读核实 3 个有效租约。账号接口复查成功 1,731、失败 30、待处理 6,839、运行中 3，已用 3,110／10,000 次。

冲突人脸上线后再次只读检查 InsightFace 留出集，仍得到训练 3,684、验证 536、测试 505，验证或测试分区仍缺少可用的正负标签组合。保留生产阈值 0.415。

## 2026-12-15 下午生产队列复核

原作业保持三路运行。只读快照显示调用已用 3,653／10,000，待处理 6,543 项，其中没有当前输入指纹可复用的成功结果。按每项至少领取一次计算，剩余 6,347 次预算至少差 196 次，尚未计入后续重试。预算保持原授权值。

同一作业当时有 33 项最终失败，其中传输失败 25 项、空结果待复核 5 项、JSON 无效 1 项、媒体临时不可用 1 项、标签建议无效 1 项。当天服务日志中该作业有 22 次传输失败事件耗时接近 5 分钟，异常均为 `OperationCanceledException`。当天 324 条分类 JSON 诊断中有 322 条以左花括号开头且缺少末尾右花括号，与输出截断的表现一致。诊断日志包括自动重试事件，最终失败项取自作业数据库。未重投失败项或修改模型配置。

## 生产并发调整至 4 路并取消调用上限

北京时间 15:41 按用户授权将生产容器设为 `PICER_CLASSIFICATION_CONCURRENCY=4` 和 `PICER_CLASSIFICATION_ENFORCE_CALL_BUDGET=0`，继续使用已部署的 IndexService 构建。重启后账户接口恢复，原作业继续领取任务，接口预算值 `0` 表示不限。数据库只读核实新进程领取了 4 个任务租约。重启后首次回读还包含旧进程的 3 个租约，Relay 来源设备已重连。配置回滚副本为 `/etc/systemd/system/picer-index.service.d/93-classification-20261215.conf.before-four-unlimited-20261215T074101Z`。
