# 2026-12-14 仓库盘符迁移

仓库内的运行时模型、清理清单和验证包从脚本或仓库位置解析。清理脚本只进行了语法检查。

本地模型服务部署接受 -ModelRoot 或 PICER_VL_MODEL_ROOT。部署生成的启动器会设置模型根目录和 PICER_RUNTIME_ROOT。模型专用环境变量优先。当前机器的外部模型仍在 D:\VL-models。

验证工具通过 PICER_LOCAL_DATA_ROOT 和 PICER_VL_MODEL_ROOT 指定外部目录，缺省从仓库同级目录查找。应用密钥可通过 PICER_MODEL_SERVER_API_KEY、用户目录下的 .picer/model-server-key、PICER_DATA_ROOT 下的 secrets 或 %LOCALAPPDATA%\Picer\secrets 提供。

本机两个迁移过来的 Git worktree 已重新绑定到 G 盘。历史清理清单继续记录生成时的路径。

## 构建与验证

构建提交 838fcc9。GUI Windows x64 自包含 Release 路径为 G:/picer/artifacts/drive-migration-20261214-release/gui/Picer.App.exe，SHA-256 为 D5272764B8971AF22A3F6CA04298DF00B3A10D4347419904D8ED901740C765F5。已核对启动进程路径、包内 coreclr.dll、中文本地模式窗口和正常退出。此次构建未打包离线模型资产。

ModelServer Release 路径为 G:/picer/artifacts/drive-migration-20261214/server/Picer.ModelServer/bin/Release/net8.0/Picer.ModelServer.dll，SHA-256 为 AB5014014FE8BACF7EC8B89E7336AF07B23DA645B71DA2385C8D30CA2D962724。两项 Release 构建均为 0 警告、0 错误。

15 项定向测试通过。Python 和 PowerShell 脚本通过语法检查，worker 的仓库默认路径及环境变量覆盖通过独立验证。已更新 D:/VL-models 下的 ModelServer 和 IndexService 启动脚本，并保留原文件备份。未重启本机服务或部署生产服务。

## 迁移后复验

- 本地 main 已同步远端。迁移前的 Relay 文件与历史提交 c04708e 的内容相符，后续远端提交已扩展该实现。原工作区快照保留在 Git stash，原提交保留在 backup/drive-migration-local-main-20261214 分支。
- 本机 ModelServer 的 8091 健康检查通过。IndexService 原证书无法在当前 Windows 用户上下文解密，经授权备份并轮换证书后，8445 健康检查通过，返回 schema 94。旧证书及端点配置备份在 G:/PicerData/service-data/certificate-backup-20261214-143120。使用旧 SPKI 固定值的本机客户端需重新确认。
- 生产分类经只读统计确认恢复。启动 MediaAgent 前，原任务有 699 项成功、3 项已分析未分类、1 项失败、7,900 项待处理，已用 1,203/10,000 次调用。启动后于 2026-12-14 14:32:40（北京时间）复查，701 项成功、3 项已分析未分类、1 项失败、7,897 项待处理、1 项已领取，已用 1,206/10,000 次调用。原任务仍在运行。
- Relay 与媒体传输专项 37 项、桌面视频专项 17 项、固定版本 FFmpeg 的真实流解码与跳读专项 1 项通过。真实来源设备经 Relay 在正式 GUI 中双击打开原图、播放视频及生产 Relay 验收仍待完成。整库分类完结统计及人工抽检仍待完成。

## 生产照片空间启动复验

修正两个 bootstrap 中的数据目录为 G:/PicerData/app-data，修复 G 盘主入口和开始菜单快捷方式。原配置和快捷方式备份在 G:/picer/artifacts/app-restore-20261214-backup。使用 838fcc9 自包含 GUI 构建打开原有生产照片空间，确认主窗口响应并且搜索框可用。通过同一已授权设备凭据和已保存的 TLS 固定值，只读读取目录，返回 8,603 张照片和 529 个视频；验证照片缩略图、原图字节及视频非零偏移范围的 4 KiB 读取。GUI 保持运行。

官方离线发布流程已通过源运行时资产检查并完成 GUI publish，但停止在 VC++ Build Tools 检测。此次生产访问走现有账号空间 HTTPS 网关。

## v1.6.5 本机离线恢复包

从提交 819bb7e 以 Release / Windows x64 自包含配置构建。使用已缓存且 Microsoft Authenticode 签名有效的 VC143 发布运行库，通过固定版本运行时、原生 DLL 和许可证校验。产物根目录为 G:/picer/artifacts/drive-migration-offline-v1.6.5-20261214。

| 文件 | SHA-256 |
| --- | --- |
| gui/Picer.App.exe | 37f366fef3e36615394427fa132bc23610807527859d34326894141bcefd67f5 |
| gui/media-agent/Picer.MediaAgent.exe | b7a2df98cfdf7d319a3c06ce6a62b4073cbc0840495f520d76ec658d1c56dad8 |
| index/Picer.IndexService.exe | 5f9fb3a6fae55c159d188b09d25372dc54f1453ab114238ad9472aa5e37801b8 |
| installers/Picer-v1.6.5-win-x64-setup.exe | a12c07b129bf74b76b7edcc8d488e460e3a493e8bdb13927b57a830d4d1383b6 |
| installers/Picer.MediaAgent-v1.6.5-win-x64-setup.exe | 274ad4d3bc35c266f49881cd4667710321c4d4869020f4221a4d72ef62fe3aaf |

GUI 离线目录加载包内 coreclr.dll、显示中文本地模式窗口并正常退出。IndexService 候选包在独立数据目录和端口启动健康检查，通过后正常关闭，返回版本 1.6.5.0 和 schema 94。未加版本参数的预检包首次启动超过原冒烟测试 45 秒期限，后续复验通过；交付候选为显式构建的 1.6.5 包。

现用生产 GUI 的远程镜像冷启动同步已完成，原程序继续运行。已恢复 MediaAgent 的当前用户开机启动入口并核对目标路径。安装器是本机恢复候选，未替换运行中的组件，也未创建发行标签。

两份安装器通过隔离安装、重复升级、卸载和用户文件保留验证。内置 FFmpeg/FFprobe 均通过合成视频生成与尺寸检查，安装后的 GUI 通过自包含启动检查。验收结果位于产物根目录的 installer-validation/b187350786754771af1600978c85fc6a/result.json。

## 本地测试入口与运行复查

修复 G:/Picer-本地测试.lnk。旧入口使用已失效的历史构建目录及 D 盘数据路径，原快捷方式保存在 G:/picer/artifacts/app-restore-20261214-backup。新入口使用已验收的 1.6.5 本地候选 GUI，测试配置与数据位于 G:/PicerData/local-test-20261214。已从快捷方式启动，核对本地模式窗口响应并正常关闭，同时生产 GUI 保持运行。

当前登录启动目录含 MediaAgent 和模型控制台入口，未执行 Windows 注销或重启。模型控制台报告视觉、转录、中文语音和 ModelServer 就绪，英文语音服务处于停止状态。Indexer 和 ModelServer 的本机健康检查通过。

生产分类原作业于北京时间 2026-12-14 15:39:28 仍在处理，已成功 763 项、待处理 7,833 项、已领取 1 项、已分析未分类 3 项、失败 3 项，已用 1,318/10,000 次调用。失败归类为两项空结果待人工复核和一项建议校验失败；本次未重新入队。

## 本机模型推理复验

修复英文 Piper 启动器仍引用 D:/en-words 的问题，改指 G:/en-words/server/tools/piper_en_server.py，原文件备份为 D:/VL-models/start-english-tts.ps1.before-drive-migration-20261214。英文语音服务通过模型控制台启动并生成 22.05 kHz WAV。

本机 ModelServer 原进程仍使用迁移前的 YuNet 检测器路径，合成图请求返回 yunet_detector_not_configured。经模型控制台仅重启 ModelServer，确认新进程健康并通过 InsightFace 模式的无脸合成图检测。此次未训练模型或使用私有照片。

合成红蓝图视觉识别、英文 WAV 转录和中文 WAV 转录均通过。中文语音服务直连和经控制台代理均成功返回 16 kHz WAV，但多次回归调用在约 6 秒时出现 HTTP 500，与当前单次合成进程的 6 秒超时相符。本次保留原超时设置。临时探针与合成数据位于 G:/picer/artifacts/local-model-regression-20261214。

## 中文 TTS 超时修复

迁移后 9、24、40 字的三个合成样本在旧 6 秒上限下分别于 6.66、6.44、6.56 秒返回 HTTP 500。原生 worker 每次请求会创建 CPU 模型实例；40 字样本脱离 HTTP 层的两次运行均生成有效 WAV，耗时 13.94 和 13.41 秒。

本机 D:/VL-models/manager/tts-server.js 将单次 worker 有界超时设为 30 秒，超时时返回 HTTP 504。保留原请求队列、取消和并发限制。20 秒的隔离端口回归通过，但在实际运行负载下仍有一个 40 字样本超时，最终本机经 8090 控制台代理的三个样本均返回有效 16 kHz WAV，耗时 8.47、9.78、23.56 秒。该变更处理提前截断，模型仍每次加载，响应耗时仍受机器负载和文本长度影响。

仅重启本机中文 TTS。外部脚本 SHA-256 为 ee04d61e5fe4131fc545d1354e95a94c258da42072032744cb3b5cd5382e0975，原文件备份为 D:/VL-models/manager/tts-server.js.before-timeout-fix-20261214。探针结果位于 G:/picer/artifacts/local-model-regression-20261214/tts-port-8090.json。
