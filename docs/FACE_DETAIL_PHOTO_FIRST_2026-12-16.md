# 人脸原图优先加载（2026-12-16）

生产日志中一次双击人脸后的 FaceDetail.People 查询耗时 98.352 秒。旧窗口在这个查询完成后才开始打开原图。

详情窗口现先加载原图，再读取人物选择项和人脸标注框。关闭窗口会取消尚未完成的加载。

Windows x64 Release 稳定构建路径为 G:/picer/artifacts/face-detail-production-20261216/gui/Picer.App.exe。其应用 DLL 的 SHA-256 为 F3F846B1DCE3FEEF078A86BFA97D0338B84DC6C41AF46ECEEED47FB3FBEBDAA3。

生产 GUI 已于北京时间 13:39 显示主窗口，旧窗口正常退出，开始菜单入口已更新，旧快捷方式保留在构建目录的 previous-gui.lnk。该构建同时包含候选组更新一致性、Relay 原图分段下载与照片描述编辑修复。窗口绑定回归通过，原图布局回归首次并行运行超时，单独重跑通过。通过既有生产授权请求问题发生时的两张原图，均返回 HTTP 200 并成功解码。
