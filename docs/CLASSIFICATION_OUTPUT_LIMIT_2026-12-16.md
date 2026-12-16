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
