# 2026-12-29 新电脑缩略图故障和单进程媒体代理

## 现场定位

新电脑 v1.6.7 的 17 张照片在 17:50 至 17:59 共发生 69 次加载失败。通过请求编号核对生产日志，云端已经完成鉴权和来源选择，缓存未命中后等待媒体代理，最终记录 media_agent_offline。原服务域名在本机发生连接重置。原地址和备用地址均解析到同一服务器。核对已有设备授权的服务标识、签名密钥和固定公钥后备份本机配置，切换至 https://catown.cloud:8445。云端代理和本地索引中继均恢复。没有清理索引或改动原件。

诊断包中的照片、视频、人物、人脸、场景描述、Florence 计数分别为 8603、529、8、28925、26、0。云端有两份符合这些计数的空间索引，均有 8593 条 CLIP 向量。客户端镜像为 0，现有镜像代码未发现该表的同步。计数相符无法确认逐项内容或实际界面渲染。

## 代理

使用 Picer.MediaAgent.exe --with-relay-source "<本机端点文件>" "<已授权媒体目录>"。沿用原来的云端设备授权和本地回环 HTTPS 校验。两个连接分别持有会话、缓存、取消和重试状态。本地分支只允许媒体读取相关操作，每 15 秒重新核对授权和端点。兼容原无参及 --relay-source 模式，合并模式同时占用两把旧互斥锁。

本机已备份两份启动快捷方式至 G:\picer\artifacts\diagnose1229\startup-192311，保留一个启动项。首次验收两个连接分别记录同一 PID 4064，重复启动合并模式和只读模式均退出。通过已授权的云端 GUI 客户端复测全部 17 张，均返回 HTTP 200 和非空 JPEG。回退时先退出合并进程，再将备份中的两份原名快捷方式还原至当前用户启动文件夹，不使用 retired.lnk。

## 诊断

工具 → 诊断中心显示本地中继状态。上报前需点击确认。上传仅含版本、计数、完整性和最多 100 条结构化缩略图失败事件。账号服务校验 GUI 身份与空间读取权限，限制 32 KiB，每设备最多 20 份，总量 2000 份。收到新报告时清理超过 7 天的记录。需要严格定时删除时需另配定时清理。运维使用 tools/get-gui-diagnostic.ps1 -Id <32位诊断编号> 通过 SSH 读取至 artifacts/gui-diagnostics。未提供公开下载接口。媒体代理离线时缩略图回退改为 503，建议 60 秒后重试。

## Release 构建

- Windows x64 GUI（沿用上一正式 GUI 的 runtime 目录） G:\picer\artifacts\diagnose1229\gui\Picer.App.exe，SHA-256 E8F24D19ABCBCBABA3C6A6A0CAD65AC868582DC13B07EFDEDA878E325334900C。
- Windows x64 驻留代理 G:\picer\artifacts\diagnose1229\agent\Picer.MediaAgent.exe，SHA-256 EE3AF750B36E9C82359A10DED0882CBEBDFD47531F06753A64A59560B1075F6E。

## 生产部署与验收

功能源码提交 47582a6。Windows Release 在该提交前用同一工作树构建。GUI 启动 PID 13788，确认路径和窗口响应，开始菜单已切换。旧快捷方式位于 G:\picer\artifacts\diagnose1229\previous-gui.lnk。新电脑可用在线版压缩包 G:\picer\artifacts\diagnose1229\Picer-GUI-win-x64-47582a6.zip，SHA-256 2F5E0E0D58BE52030DF3695B501298611D39CFF7728FACCBAAB53F0951B47235，不含离线组件。没有远程替换新电脑的 GUI。

Linux x64 Release 提交 47582a6，路径 G:\picer\artifacts\diagnose1229\server\20261229T113310012Z\publish\Picer.IndexService，SHA-256 fa8cbda78207dadb3b36150d555ecc9fd0bba6320a6619f23b120b5e27a04633。首次空间不足，12 月 22 日两份旧备份已在 /opt 压缩、逐文件对比并生成校验文件。重新通过 5 个数据库的预检、停写备份和升级验证。回滚目录 /opt/picer-index.backup-20261229T113310012Z。重启后代理和中继自动重连，17 张均再次返回 JPEG，已授权客户端提交全零计数合成报告，运维脚本按回执拉回并验证成功。

Debug 测试构建零警告。账号、媒体代理、中继和缩略图筛选回归 24/25 通过，普通中继集成测试两次在不同阶段达到 90 秒上限。使用仓库自带 PICER_RELAY_LARGE_CATALOG_TEST=1 单独复跑同一测试，包含一万张照片及更长时间上限，通过。未运行完整测试集。未在新电脑直接观察照片详情和缩略图绘制。
