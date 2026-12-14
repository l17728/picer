# 2026-12-14 仓库盘符迁移

仓库内的运行时模型、清理清单和验证包从脚本或仓库位置解析。清理脚本只进行了语法检查。

本地模型服务部署接受 -ModelRoot 或 PICER_VL_MODEL_ROOT。部署生成的启动器会设置模型根目录和 PICER_RUNTIME_ROOT。模型专用环境变量优先。当前机器的外部模型仍在 D:\VL-models。

验证工具通过 PICER_LOCAL_DATA_ROOT 和 PICER_VL_MODEL_ROOT 指定外部目录，缺省从仓库同级目录查找。应用密钥可通过 PICER_MODEL_SERVER_API_KEY、用户目录下的 .picer/model-server-key、PICER_DATA_ROOT 下的 secrets 或 %LOCALAPPDATA%\Picer\secrets 提供。

本机两个迁移过来的 Git worktree 已重新绑定到 G 盘。历史清理清单继续记录生成时的路径。

## 构建与验证

构建提交 838fcc9。GUI Windows x64 自包含 Release 路径为 G:/picer/artifacts/drive-migration-20261214-release/gui/Picer.App.exe，SHA-256 为 D5272764B8971AF22A3F6CA04298DF00B3A10D4347419904D8ED901740C765F5。已核对启动进程路径、包内 coreclr.dll、中文本地模式窗口和正常退出。此次构建未打包离线模型资产。

ModelServer Release 路径为 G:/picer/artifacts/drive-migration-20261214/server/Picer.ModelServer/bin/Release/net8.0/Picer.ModelServer.dll，SHA-256 为 AB5014014FE8BACF7EC8B89E7336AF07B23DA645B71DA2385C8D30CA2D962724。两项 Release 构建均为 0 警告、0 错误。

15 项定向测试通过。Python 和 PowerShell 脚本通过语法检查，worker 的仓库默认路径及环境变量覆盖通过独立验证。已更新 D:/VL-models 下的 ModelServer 和 IndexService 启动脚本，并保留原文件备份。未重启本机服务或部署生产服务。
