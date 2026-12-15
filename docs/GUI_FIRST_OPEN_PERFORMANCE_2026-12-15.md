# GUI 首开加载顺序调整

首阶段源码提交 `32f53d5`。远程启动时，来源列表和浏览元数据各发起一次请求。来源列表由搜索与目录树共享，浏览元数据供目录树、筛选项和人物模型选项复用。来源初次设置不再额外发起一次即将被取消的搜索。远程目录树可先于筛选项就绪，新增 `directory-tree-ready` 启动事件。

视频目录在首次进入视频页时加载，重复切回复用列表。镜像刷新复用来源列表请求，并跳过本次会话中尚未打开的视频页。人物模型选项在进入人物页时准备，待分类列表与小图仍沿用现有加载流程。目录与视频的分页方式、各页按记录增量刷新以及生产库首屏计时仍待后续验证。

Windows x64 自包含 Release 候选为 `G:\picer\artifacts\gui-first-open-20261215\gui\Picer.App.exe`。EXE 的 SHA-256 为 `61BD66F23AE4D16107590288C5472875434CB6712A996E08E3A583FBD4D10639`，同目录 DLL 的 SHA-256 为 `D2AD1C1A4FA86C2AAFB04A36EE83020A03DB53F95339121E7CED1DD286DEAAAB`。Debug 和 Release 严格构建均通过。Release 隔离冒烟确认窗口响应、使用包内 `coreclr.dll` 并正常退出，证据位于 `smoke/package-smoke-4ee87dc8d715446e81bca81d2c8d9928/result.json`。现用 GUI 与快捷方式尚未切换。

桌面专项首轮 9/10 通过，覆盖搜索分页、人物首开和分类焦点。目录树用例在目录页签就绪前查询控件而失败。测试改为等待主窗口及目录页签后，目录树定向复跑 1/1 通过。证据为构建根目录下的 `desktop-first-open.trx` 和 `directory-first-open-rerun.trx`。
