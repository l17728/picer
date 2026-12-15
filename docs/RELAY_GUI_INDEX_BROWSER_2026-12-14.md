# 从 GUI 浏览 Relay 设备索引

在 GUI 菜单选择「浏览设备索引（Relay）」后，从当前照片空间的设备列表连接索引设备，再选择媒体来源和照片或视频。列表按设备索引分页显示，双击打开原图或启动视频播放器。该窗口使用独立的只读连接和按来源设备隔离的媒体缓存身份。

账号 IndexService 通过 `PICER_INDEX_ENABLE_RELAY_DATA=1` 启用数据连接。来源端需要照片空间所有者批准的 `relay.connect` 设备授权。现有授权和文件读取权限继续由 Relay 网关验证。

- 功能提交 `17b8d76e1a7e28875ea11889a825d7932615e55b`，已推送 `origin/main`。
- 隔离的 Relay 和账号媒体路由专项 4 项通过，覆盖来源枚举、照片原图字节、视频关键帧及非零偏移读取。
- 所有者审批后，本机 IndexService 使用专用设备授权接入生产。云服务部署 `20261214T114844082Z` 已通过健康和版本验证，Linux x64 SHA-256 为 `2c774019b75bff7e906cc64c0ee12a5fad1678c5a38bc32dbf2255e1c4458646`，五库备份为 `/opt/picer-index.backup-20261214T114844082Z`。
- 实际本机索引为空，验收使用独立来源中的一张合成原图和一段合成视频。WPF 窗口已通过生产连接显示来源及两种记录，原图的 26,482 字节与源文件一致。
- 生产链路上视频大范围读取出现超时。提交 `e19d14d` 将请求拆为最多 128 KiB 的范围，逐段校验文件版本和范围。使用 Release 客户端重新读取 26,482 字节原图和 783,667 字节视频，结果均与源文件逐字节一致；另验证非零偏移的 131,072 字节及 FFmpeg 解码一帧。外部播放器窗口和主 GUI 全量索引模式切换仍待验收。
- 含分段修复的 Windows x64 自包含 Release 1.6.5 位于 `G:\picer\artifacts\face-relay-stream-20261214\gui\Picer.App.exe`，SHA-256 `E03B62854475E426A2743AA51D82F6E2E82F92D796F756CD2FD627E4CF3981E1`。同目录 `Picer.App.dll` 的 SHA-256 为 `6D3D6A55B182907C98599C5DC8432A34029FAD5B021BB81EBBF98D80C39F512C`。通过严格构建、Relay 专项和隔离自包含启动，G 盘及开始菜单正式入口已更新。
- 隔离验收来源已退出，授权转给本机正式 8445 IndexService。新进程 22976 从离线候选的 `index/Picer.IndexService.exe` 启动，并重新连接生产 Relay。原本机启动脚本备份为 `D:\VL-models\start-index-service.ps1.before-relay-20261214`。本机正式索引仍为空。生产照片空间原分类作业继续运行，复查成功 1,024、失败 9、待处理 7,569、运行中 1、调用 1,795／10,000。

## 2026-12-15 外部播放验收补记

在包含冲突人脸功能的构建上，桌面播放与浏览专项 8 项、Relay 连接与账号路由专项 4 项通过。使用独立账号服务、独立来源 IndexService 和合成 H.264 视频，从实际 WPF「设备索引（Relay）」窗口连接来源、切换视频并打开所选视频。外部验证窗口读取回环流，使用包内 FFmpeg 跳到第 2 秒并显示 640×360 帧。验证输出保存在 `G:\picer\artifacts\relay-playback-followup-20261215\isolated-player-probe-v3.log`，测试证据为同目录下的 `playback-desktop.trx`、`relay-core.trx` 和隔离播放器帧。生产照片空间未加入合成测试记录。

只读复核本机正式 Relay 索引仍为 0 个来源、0 张照片和 0 段视频。生产真实素材播放需等待来源包含已授权媒体。该次窗口验证使用独立 FFmpeg 验证播放器，尚无 VLC 或 mpv 的同链路验收结果。主 GUI 全量索引模式切换仍待验收。

## 2026-12-15 真实媒体隔离复验

从 MediaAgent 已授权的媒体目录选取一张真实 JPEG 和 `DXXT7429` 视频，在隔离的账户服务和来源 IndexService 中复验。经 Relay 读取的原图共 2,229,406 字节，SHA-256 与源文件一致。从实际 WPF「设备索引（Relay）」窗口打开该视频后，独立 FFmpeg 验证播放器经回环流跳转至第 2 秒并解码出 720×1280 画面，视频源文件的 SHA-256 前后一致。探针结果位于 `G:\picer\artifacts\relay-playback-followup-20261215`。正式 GUI 路径、构建提交与校验值见[冲突人脸交付记录](FACE_ASSIGNMENT_CONFLICTS_2026-12-15.md)。

## 2026-12-15 生产 Relay 小范围验收

用户授权后，通过本机 IndexService 的同步接口登记已授权目录中的一张照片和 `DXXT7429` 视频。生产照片空间通过已配对的 Relay 列出 1 个来源、1 张照片和 1 段视频。原图完整读取后 SHA-256 与源文件一致，视频在 160 KiB 偏移处读取的 128 KiB 与源文件一致。验收前后两份原文件的 SHA-256 相同。验收仅读取这两份文件，临时读取代理随验收结束退出，索引保留两条已获准的记录。

连接生产 Relay 的 WPF 验收窗口显示了照片，并触发视频下载回退。下载所得视频经 FFmpeg 从第 2 秒解码成功。隔离环境已完成流式播放器验证，生产连接下的外部播放器流式解码仍待通过。证据位于 `G:\picer\artifacts\relay-playback-followup-20261215` 下的 `production-real-media-fixed.log` 和桌面探针日志。

同日流式复验通过。独立 FFmpeg 探针经现有视频回环代理读取 2,104,510 字节，在 66.8 秒内成功解码视频第 2 秒。将外部验证播放器的等待上限从 35 秒调至 150 秒后，从连接生产 Relay 的 WPF「设备索引（Relay）」窗口打开视频，外部验证播放器通过流式连接显示第 2 秒的 720×1280 画面。复验使用同一来源索引和限定两份文件的临时读取代理，正式程序代码及配置未改动。验收后原件校验值一致，临时代理退出。日志为同目录的 `production-stream-diagnostic.log`、`production-desktop-stream-rerun.log` 和 `production-stream-agent.log`。
