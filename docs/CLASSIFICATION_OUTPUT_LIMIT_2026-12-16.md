# 分类模型输出截断与重试

生产最近 100 条分类失败尝试中有 85 条为 JSON 无效。最近 100 条 JSON 诊断均以左花括号开头且缺少末尾右花括号。读取模型响应时，以前只保留正文，丢失了流式结束帧里的 `finish_reason` 和用量。

分类现在区分模型明确报告的输出上限与其余无效 JSON。达到输出上限的响应进入现有持久化重试和候选复核，待重试项继续按原预算计数。首轮结构化响应将观察限制为 80 字符、单条依据限制为 48 字符，提示要求依据尽量在 20 字内。分类记录已校验响应的预览耗时、模型响应耗时及结束原因，模型提供用量时一并记录输出 token 数。

真实模型试跑使用空白图、合成收据和已授权照片。三次均收到 HTTP 429，本机模型代理随后报告 4 个槽位均被占用。生产提速幅度待对照实测。

Windows x64 Release 已通过独立数据根启动检查。Linux x64 自包含 Release 构建使用严格警告检查。

| 文件 | 构建路径 | SHA-256 |
| --- | --- | --- |
| GUI | `G:\picer\artifacts\classification-output-20261216\gui\Picer.App.exe` | `287B2454DD77F35158CA7A9FDB5677C39B21B6A88F488DC7347CD3904215D6A5` |
| GUI 核心程序集 | `G:\picer\artifacts\classification-output-20261216\gui\Picer.Core.dll` | `0B9F1B0587B81D6E28D068D76C98BC75E75B6A6F69F621B3803B972B4FC2D8DD` |
| IndexService | `G:\picer\artifacts\classification-output-20261216\index\Picer.IndexService` | `9C5917AE33F7609790AC171632F8783CAED57AEBD492353CB93ECA2B766BB931` |
| IndexService 核心程序集 | `G:\picer\artifacts\classification-output-20261216\index\Picer.Core.dll` | `63734239FB5F48B75C50D72626C53FD9D84CEBC661A9A631FE3FBEED6A00DB64` |

## 生产部署

生产 IndexService 已部署 `35f92a2`，部署编号 `20261216T023458368Z`。单文件 Release 位于 `G:\picer\artifacts\classification-output-deploy-20261216\20261216T023458368Z\publish\Picer.IndexService`，SHA-256 为 `3915776BDD13F897FE22CAFF6B2CED98FF78C148BB953ECC18E067FF242FB2F0`。五个数据库的停写快照和旧服务程序位于 `/opt/picer-index.backup-20261216T023458368Z`。健康检查、版本标识、原分类作业续跑及生产 Relay 只读复查通过。

部署前的 15 分钟成功 22 张，其中 6 张一次成功。此前一小时成功 100 张，其中 39 张一次成功。两组均按生产同一作业的结果落库时间统计。

新版从北京时间 10:39:34 启动后的约 5 分钟内成功 21 张，其中 17 张一次成功，短时折算约为每小时 252 张。该窗口包含重启后的租约过渡，和旧版的统计窗口长度不同。新版日志记录到两次模型输出截断和一次输出不完整，任务按既有重试流程处理。模型回传结束原因，但日志中的输出 token 计数缺失。已校验响应的模型请求中位耗时约 30.6 秒，媒体准备中位耗时约 5.6 秒。
