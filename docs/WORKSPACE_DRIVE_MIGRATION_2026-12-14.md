# 2026-12-14 仓库盘符迁移

仓库内的运行时模型、清理清单和验证包从脚本或仓库位置解析。清理脚本只进行了语法检查。

本地模型服务部署接受 -ModelRoot 或 PICER_VL_MODEL_ROOT。部署生成的启动器会设置模型根目录和 PICER_RUNTIME_ROOT。模型专用环境变量优先。当前机器的外部模型仍在 D:\VL-models。

验证工具通过 PICER_LOCAL_DATA_ROOT 和 PICER_VL_MODEL_ROOT 指定外部目录，缺省从仓库同级目录查找。应用密钥可通过 PICER_MODEL_SERVER_API_KEY、用户目录下的 .picer/model-server-key、PICER_DATA_ROOT 下的 secrets 或 %LOCALAPPDATA%\Picer\secrets 提供。

本机两个迁移过来的 Git worktree 已重新绑定到 G 盘。历史清理清单继续记录生成时的路径。
