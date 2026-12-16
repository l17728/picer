# 本机 Relay 常驻读取代理

Windows MediaAgent 新增 `--relay-source <服务端点文件> <媒体根目录>`。此模式使用独立进程单例，从本机 HTTPS 端点文件读取证书公钥和 DPAPI 保护的令牌，并验证所选目录已在当前代理配置中授权。连接声明原图、缩略图与视频分段读取能力。现有云端分类代理保持在线。

本机来源通过独立的「Picer Relay 原件读取」登录启动快捷方式启动。进程 21500 从下列正式构建运行并连接本机 IndexService。原云端代理进程 18932 仍在线，生产分类作业保持四项在途。已核对本机 IndexService 仍有独立登录启动任务。

| Release 文件 | 构建路径 | SHA-256 |
| --- | --- | --- |
| Windows MediaAgent | `G:\picer\artifacts\relay-resident-agent-20261216\agent\Picer.MediaAgent.exe` | `EA960B5741AEB0F7A2F67205B44F352B083545A144F92AF8E6D078316617C976` |
| MediaAgent 程序集 | `G:\picer\artifacts\relay-resident-agent-20261216\agent\Picer.MediaAgent.dll` | `2EA6ACDA118F68F0A79AF0CD7DD0DFCEEE9F2C60FD34D6C2BEE22F8D50BD7BC3` |

严格 Release 构建及 12 项代理设置回归通过。通过正式公网 Relay 确认 8,603 张照片和 529 段视频仍可完整分页，抽样照片原件 SHA-256 和视频非零偏移分段字节与本机文件一致。沿 GUI 同一 `VideoPlaybackProxy` 回环播放链路从 `DXXT7429` 第 2 秒解码一帧，传输 2,104,510 字节，用时 46.05 秒。验证全程使用常驻代理。

正式 GUI 已切到 Relay 浏览，并通过键盘命令打开「读取照片」窗口。自动化双击未能触发照片预览窗口，外部播放器偏好保持用户现有设置。原图字节和视频解码证据来自上述公网探针。
