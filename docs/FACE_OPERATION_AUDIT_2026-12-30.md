# 2026-12-30 人物页与分类记录核对

实现提交 2d0a49b。人物页显示所选模型的 WorkQueue，另列本机全部模型的历史分类操作，三条刷新路径不再相互覆盖复核信息。诊断中心和人物页共用 ReadFaceOperationAudit，目录操作单列。远端旧版诊断接收器仍只保留原有统计字段，本次未部署服务端。

## 本机验收

当前模型 insightface-arcface 的服务端快照分区共 18053 张，不分类 12358、已命名 5693、待分类 2，待确认和待命名均为零。通过 Windows UI Automation 打开正式人物页并点击刷新，前后均显示相同分区，分类操作待提交 0，历史复核记录 73 条，归属核实 73 条，缺少拒绝记录 32 条。

73 条都是保留人工归属的 resolve_conflict 操作，涉及 73 张不同的脸。只读核对代次、模型、当前确认归属、带服务端版本的人工状态和冲突解决标记。41 条有对应的模型建议拒绝记录，32 条未查到。历史表未保存具体失败原因，不能断定原操作成功或失败原因。2 条待处理的人脸状态元数据冲突与这 73 条没有重叠。没有补写拒绝记录、改写历史回执或修改人物归属。

核心专项通过 8 项，GUI 项目专项通过 9 项，未跑全量回归。正式 GUI 进程 7764 与开始菜单目标相同，沿用本机 runtime。Windows x64 Release 自包含路径 G:\picer\artifacts\audit-20261230\gui\Picer.App.exe。SHA-256 如下。

- Picer.App.exe 81C6412C81E782F2F96E5F8540215199858FAF8174DF072515031047DB914A05
- Picer.App.dll 3E169D9ED938784DFB7981956838AA1A3E8C39A6928812B3D3ECB5D0BC4E8535
- Picer.Core.dll 0D0BE9C43DC0CE7B6792625B6C4BF09636DE2325DAF4AC9E175E3339B74DA4A3
- [中转站下载](https://catown.cloud/picer/Picer-GUI-win-x64-audit-20261230.zip) 对应 G:\picer\artifacts\audit-20261230\Picer-GUI-win-x64-audit-20261230.zip，未含离线 runtime。HTTP 200 完整下载 154133168 字节，SHA-256 一致，为 556ed0936f7d7aa07800823909dfae41fd64c2693ff546ebb7e8e27a35722d0e。
