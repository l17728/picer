# 人脸原图窗口随窗口缩放

双击人脸后，原图按比例填满窗口内的预览区域，人脸框在同一坐标空间同步缩放。「人脸操作」可展开确认和纠错面板。窗口顶部显示源照片的文件名，支持选择文本和一键复制。

## Release 构建

- 源码提交 `37a28a6c0376197a9cd729533ede69fcb17e00bb`。
- Windows x64 Release 1.6.5 严格构建，0 警告、0 错误。
- `G:\picer\artifacts\face-photo-fit-20261214\release\Picer.App.exe` 的 SHA-256 为 `CB488260B24BB4FB28D88F5F23FD2DBDDF7D6476ECD88DA97A9294BE73A1AD99`。
- 同目录 `Picer.App.dll` 的 SHA-256 为 `AEF4D69BC68423CC5B2DEE30132F2FA94BCCE2EB6993432A241BF61975D62B40`。
- 定向回归 2 项通过，覆盖真实 WPF 布局下的窗口尺寸变化、原图宽高比、源文件名及人脸归类焦点。实际剪贴板写入尚未手动验收。
- 生产 GUI 仍从先前版本运行，新版尚未进行独立 GUI 进程启动验收。
