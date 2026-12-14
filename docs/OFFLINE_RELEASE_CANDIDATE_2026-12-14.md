# 1.6.5 离线安装候选

以干净工作树中的提交 `17b8d76e1a7e28875ea11889a825d7932615e55b` 构建 Windows x64 自包含 Release，包含人脸分类撤销、原图缩放与文件名复制，以及 Relay 设备索引浏览。构建根目录为 `G:\picer\artifacts\face-undo-relay-offline-20261214`。

| 文件 | SHA-256 |
| --- | --- |
| `gui/Picer.App.exe` | `95a9d3f448c8223bbec7bdd69967e679e8aa3dfb751df29d503f7b2bcd3b4cde` |
| `gui/Picer.App.dll` | `ebe6dd36fb2feda92a30574d89f810054419c0d5f9a3339ff0b5bddfa0450e2f` |
| `gui/media-agent/Picer.MediaAgent.exe` | `eb7dd26bc34b469057d9aaaca209e121fc7538ea104b57ba656a25e27087edbf` |
| `index/Picer.IndexService.exe` | `1a59f0d0a7091929c7b4b6b58a8a2819da1c366455ddc514e82c0c0dc1370634` |
| `installers/Picer-v1.6.5-win-x64-setup.exe` | `d1eead07e04b34242ef66b7e362968b1744e711dd40bb6acafa4964544b0fb11` |
| `installers/Picer.MediaAgent-v1.6.5-win-x64-setup.exe` | `9b708db46f164349a8f1efaf494d9a3611a6e1a353dec00fada88ef9e43e70d8` |

两个安装包通过隔离安装、重复升级、卸载和用户文件保留检查，内置 FFmpeg 和 FFprobe 通过合成媒体验证。GUI 自包含冒烟首次超过 45 秒，使用 240 秒观察上限重试，通过包内 `coreclr.dll`、实际进程路径、响应和正常退出检查。结果位于构建目录下 `installer-validation/3544264d8e7546af9afe83ea07d70e7f/result.json`。

整套解决方案严格 Debug 构建为 0 警告、0 错误。普通桌面回归 180 项通过、4 项失败，涵盖本地账号同步、人物页首屏、照片分页竞态和 InsightFace 模型空间。普通核心回归已启动。当前为本机发布候选，后续 Relay 视频分段修复已另行构建为 GUI Release，安装包重打及发行标签待回归收尾。见[生产 Relay 验收](RELAY_GUI_INDEX_BROWSER_2026-12-14.md)。
