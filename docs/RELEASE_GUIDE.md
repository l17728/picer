# Picer 安装指南

2026-12-30 更新。Windows x64 正式安装包仍为 [v1.6.7](https://github.com/l17728/picer/releases/tag/v1.6.7) 的 `Picer-v1.6.7-win-x64-setup.exe`。仓库为私有，下载需要访问权限。当前用户安装无需管理员权限，目标系统为Windows 10/11 x64。升级前退出GUI和驻留程序；若Windows提示文件被占用，请停止对应旧进程后重试，不强行覆盖正在使用的文件。

缩略图窗口全量预取的独立 GUI 更新包于 2026-12-30 发布在中转站：[下载 Windows x64 GUI ZIP](https://catown.cloud/picer/Picer-GUI-win-x64-windowwarm-20261230-0e9949a-portable.zip)，SHA-256 为 `501d65c813e837d2524ac64183aef44f3ab79dc93f47179521295a128548d856`。它不是新的正式 GitHub Release，也不包含 MediaAgent；关闭 GUI 后把 ZIP 内全部文件解压覆盖到现有 GUI 程序目录。[完整构建记录](THUMBNAIL_FULL_WINDOW_PREFETCH_2026-12-30.md)

## 普通 Windows 用户选择哪个安装器

| 资产 | 安装内容与用途 |
| --- | --- |
| `Picer-{版本}-win-x64-setup.exe` | GUI 与同包 MediaAgent；中文当前用户安装，无需管理员权限 |
| `Picer.MediaAgent-{版本}-win-x64-setup.exe` | 仅安装原媒体所在电脑的驻留代理；中文当前用户安装，无需管理员权限 |
| `Picer-{版本}-win-x64-binary.zip` | GUI 解压包，适合手动部署 |
| `Picer.MediaAgent-{版本}-win-x64-binary.zip` | 独立代理解压包 |
| `Picer.IndexService-{版本}-win-x64-binary.zip` / `Picer.IndexService-{版本}-linux-x64-binary.tar.gz` | Windows/Linux 索引服务，管理员手动配置 |
| `Picer.ModelServer-{版本}-win-x64-binary.zip` / `Picer.ModelServer-{版本}-linux-x64-binary.tar.gz` | 模型 API、worker 与 setup-modelserver.py 环境准备脚本 |
| `Picer-{版本}-win-x64-full.zip` / `Picer-runtime-{版本}-win-x64.zip` | 完整 GUI 与固定 runtime 离线包；纯远程 GUI 无需这些模型资源 |
| SHA256SUMS.txt | 实际发布资产的完整 SHA-256 校验清单 |

两个安装器都包含自包含 .NET 和应用目录内的 MSVC CRT，不要求用户另外安装 .NET 或 VC++ Redistributable。GUI 内含代理，代理目录下 tools/ffmpeg 提供 ffmpeg.exe、ffprobe.exe 及 LICENSE，独立代理使用同样的相对目录；程序自动发现工具。普通 GUI/代理用户不再需要手动下载视频工具或设置工具路径。

GUI 包含播放代理所需的 ASP.NET Core/Kestrel 库，无需额外安装运行时。远程照片预览、分块下载、流式播放以及新连接复用、源端描述预处理、后台一致性检查需要配套升级 GUI、Agent、IndexService。自动模式对识别到的 VLC/mpv 尝试流式，其他播放器默认下载。播放器由用户选择已安装的程序；其编码支持取决于播放器本身。后台维护不扫描新文件，不影响描述任务启动。

目标系统为常规 Windows 10/11 x64。安装器目前没有代码签名凭据，因此未签名，Windows 可能显示“发布者未知”或安全提示；一键安装不绕过系统保护，应从正式 Release 下载并核对哈希。Windows N/Server 的 Media Foundation 等系统可选组件不随包提供，不能承诺这些特殊系统无需额外系统配置即可具备全部本地媒体能力。

安装器面向当前 Windows 用户；升级保留连接、配对和目录授权配置。卸载只移除程序及程序注册的启动入口，不删除用户图库、索引或用户配置。两个安装器的安装、重复安装升级、卸载及数据保留已在 Release 流水线验证。独立代理默认创建登录自启入口；隔离测试禁用了自启任务，未模拟系统注销再登录。未配置的新代理先展示设置，不因自启自行连接未知服务或授权目录。

安装目录与用户数据目录分开。升级涉及数据库时仍须关闭同库写入者、备份 DB/WAL/SHM，再执行 schema 迁移；自动安装依赖不取消数据库保护要求。下载后按正式 Release 的 SHA256SUMS 校验安装器，不混用旧程序目录中的 DLL。

## GUI 首次使用：不需要编辑 JSON 或环境变量

纯远程 GUI 只连接索引服务，不需要 Python、CUDA 或模型/runtime 包，也不需要用户单独准备 FFmpeg/FFprobe。安装包带代理不表示必须启用代理；GUI 同机自动管理已授权代理也不能解释成 GUI 自身依赖模型执行环境。

GUI 安装器不会创建驻留代理的 Windows 登录自启入口，新装 GUI 的本机代理默认关闭。远程模式启动时，只有此前启用了本机代理、配置了服务地址，并能解析出本机源目录或已保存的修复授权目录，GUI 才会尝试启动同包代理；其目的是让兼作媒体源主机的电脑继续提供原图和视频。纯远程查看电脑无需启用它。切换到远程模式不会自动停止已经运行的代理；独立代理安装器的登录自启设置也独立保留，以免中断其他客户端读取这台电脑的媒体。

已有账号连接生产服务时，请先同步 Windows 时间。在 **文件 → 一键配置新服务…** 中填写 `https://catown.cloud:8445` 和已有照片空间的用户名、密码，点击 **开始配置**。本次双域名更新只需升级 IndexService。自建实例请使用自己的服务地址。

手动选择照片空间时，从 **文件 → 连接索引服务…** 选择远程模式，点击 **登录照片空间 / 导入设备认证文件…**，在目标电脑发起浏览器配对，登录账号并批准该电脑，下载并导入 `.picer-auth`，点击 **使用此照片空间 → 保存并重启**。完整按钮步骤见[在另一台电脑登录已有照片空间](LOCAL_ACCOUNT_REMOTE_GUI_GUIDE.md)。仅在浏览器登录，或者只导入 `.picer-service` 地址文件，都不会完成 GUI 授权。

以下共享令牌配置只适用于仍使用旧令牌兼容模式的服务。从“文件 → 连接索引服务…”进入中文配置：

1. 选择远程模式，填写管理员提供的 HTTPS 服务地址和访问令牌。
2. 点击“验证连接”。程序先只做 TLS 握手获取证书，此时不发送 HTTP 请求或令牌。
3. 程序显示服务地址和证书公钥的 SHA-256 指纹。通过可信渠道与管理员核对，再明确确认；默认选择不信任。
4. 确认后程序固定该证书公钥，禁止验证请求重定向，检查健康和受保护的只读访问。
5. 验证成功后“保存并重启”。令牌由 Windows 当前用户 DPAPI 加密保存；修改地址或令牌后必须重新验证。

显示给用户的 SHA-256 指纹用于核对；配置保存的是协议要求的原始 DER SPKI 公钥，不需要用户抄写几百字节的 Base64。拒绝确认、超时或验证失败不保存新连接。连接验证不启动扫描、模型分析或训练。

未选择模式时界面提示连接入口，不把缺少本地模型当作安装失败。远程模式初始化后不执行通用本地运行组件缺失检查；明确选择本地模式后，本地执行的具体功能仍须相应组件。原始媒体只读约束不变。

服务端首次生成及跨电脑使用：IndexService 没有预设或已有令牌时生成随机 32 字节令牌；没有证书时自动生成自签名证书。当前生产服务已启用账号门户、多租户照片空间和逐设备授权。GUI 用户可从“文件 → 连接索引服务…”选择远程模式，再点“登录照片空间 / 导入设备认证文件…”；登录已有账号、选择已有照片空间、批准此电脑的配对请求、导入 `.picer-auth` 并保存重启。`.picer-service` 只提供服务地址，不含登录凭据。完整点击步骤见[在另一台电脑登录已有照片空间](LOCAL_ACCOUNT_REMOTE_GUI_GUIDE.md)。旧版共享令牌仍仅供兼容旧服务使用；不能把 DPAPI 配置文件复制到另一台电脑当作可移植授权。

## 驻留代理首次使用

在原照片/视频所在电脑安装独立代理，或启用 GUI 包中的代理。使用中文设置填写服务地址、令牌，获取并核对证书指纹，再选择一个或多个允许读取的目录根节点。只有用户允许的 N 个目录及其子树可作为源媒体范围；未配置目录时不自动扫描整盘。

代理通过托盘入口打开设置、重新连接或退出；登录自启沿用已保存授权，新增目录或修改连接由用户操作。令牌按当前用户加密保存，升级继续使用已有配置。包内 FFmpeg/FFprobe 自动发现，无需普通用户设置 PICER_FFMPEG_PATH。已有管理员环境变量配置作为兼容入口，不能覆盖或扩大用户授权范围。

视频处理链路为 GUI → IndexService → 源电脑 MediaAgent → 包内 FFmpeg/FFprobe。代理只转发模型请求时不需要 Python/CUDA；要使用 ASR、VL、人脸、TTS 等能力，管理员仍须配置真实模型端点。代理在线或显示 ready 不等于模型质量验收完成。

## 依赖按运行角色划分

| 角色 | 用户需要准备什么 |
| --- | --- |
| 纯远程 GUI | 管理员提供的服务地址、令牌及可核对的证书指纹 |
| 源媒体 MediaAgent | 相同连接信息及用户选择的允许目录；视频工具由安装包提供 |
| IndexService（代理派发模式） | 服务数据目录、认证/TLS 和连接到媒体代理的配置 |
| ModelServer Python worker | Python、脚本安装的依赖及已获授权的模型权重；CPU 为默认 |
| GPU 模型部署 | 相容 GPU 驱动与 GPU 运行环境由管理员准备，不能由 GUI 安装器代替 |
| 独立 Qwen/ASR/TTS 服务 | 按对应服务准备其模型和执行环境，不包含在 GUI 安装契约中 |

在同一台电脑安装 GUI、代理和模型时会同时出现这些组件，但各自职责仍独立。模型权重体积与授权各异，不把全部模型打入普通 GUI 安装器，也不宣称其完全离线具备任意模型能力。

## 服务端手动安装

IndexService 解压对应 Windows/Linux 二进制包，配置 PICER_INDEX_DATA_ROOT、PICER_INDEX_SERVICE_PORT 和 PICER_INDEX_SERVICE_TOKEN。Windows 启动 Picer.IndexService.exe；Linux 为 Picer.IndexService 设置可执行权限后启动。生产环境配置 HTTPS、访问控制、进程管理及备份。服务端与 GUI 使用同一配对公钥协议，不能为省略证书确认而关闭验证。

ModelServer 的 Windows/Linux 包均携带 setup-modelserver.py、worker 和固定依赖清单。准备 Python 3.10–3.12 x64 与已获授权的模型文件，在解压目录执行以下命令即可建立隔离 venv、安装固定依赖并加载验证识别模型与 YuNet（路径替换为实际模型文件）：

```powershell
python setup-modelserver.py --model sface --model-path "D:\models\sface.onnx" --detector-path "D:\models\yunet.onnx"
```

```bash
python3 setup-modelserver.py --model sface --model-path /srv/models/sface.onnx --detector-path /srv/models/yunet.onnx
```

默认 CPU；需要 GPU 时显式增加 `--device cuda`，需相容 CUDA 12.4 的驱动与可用 GPU。可用 `--venv` 指定独立环境，不在原环境直接切换 CPU/CUDA。Linux Python 需可用的 venv 模块；Windows Python worker 还须满足其原生依赖所需的 VC++ x64 运行库，这属于服务器环境，不是 GUI 用户前置依赖。成功后在启动服务前读取 venv 内的 worker-env.ps1 或 worker-env.sh；`--check` 仅复核已准备环境，不安装依赖、不写配置。`--embeddings-only` 只验证预计算向量校准，不能据此声称图像检测/向量提取已就绪。

脚本不自动安装 GPU 驱动，不下载授权未确认的模型权重。默认安装需要访问 pypi.org 与 download.pytorch.org；完全离线服务器需另行由管理员准备并部署兼容环境，当前命令不提供自动离线依赖安装。模型服务配置 PICER_MODEL_SERVER_API_KEY 和 HTTPS/受控反向代理；准备环境成功后还须启动服务，验证健康及一次实际模型请求。

## 验证与发布边界

安装器及资产校验见 [v1.6.7 发布验收](RELEASE_1_6_7_2026-12-18.md)。服务端独立部署，配置项、备份和验证见[双域名部署与实机验证](INDEX_SERVICE_ALTERNATE_ORIGIN_2026-12-27.md)。

首次配对与允许目录由隔离 UI/协议测试验证；安装后程序、视频工具及自包含运行环境另有实际运行证据。它们不等同于真实用户注销登录或所有硬件环境验收。构建和外部 CLI 失败须停止；每个上传资产小于 2 GB，完整离线资产仍保留固定哈希及许可证门禁。模型质量、真实场景和硬件验收按各自范围记录。

## v1.1.2 历史发布

v1.1.2 于 2026-10-10 00:45:21 UTC 正式发布，非草稿、非预发布。Release 回归 610/610 单元、73/73 WPF，离线构建通过；当时为六个二进制包、完整 GUI、runtime 共八个包及其他说明/清单，共 13 项资产，摘要校验完成。

旧 v1.1.2 提供解压包而非本页的新 setup.exe；其固定 runtime 只附 ffmpeg.exe，源代理仍需额外 ffprobe.exe。这个旧版限制由 v1.3.5 新代理工具打包契约解决，不能反向声称旧包已经包含。本轮尚未改变 v1.1.2 的发布事实。

## 安装包大小与校验

GUI 安装器为 **325,997,754 字节（约 326.0 MB / 310.9 MiB）**，包含 GUI、同包驻留代理和上述运行依赖，不包含所有模型。SHA-256：

```text
14338f3f9776ef059094d94172fcd8ffafff49399c886c473dd44923cd221128
```

下载后用 `Get-FileHash -Algorithm SHA256 <安装包路径>` 与对应 Release 的统一 `SHA256SUMS.txt` 核对；不同版本不能混用校验值。安装器下载位置由用户选择，不是程序默认安装目录。

## 选择运行方式

| 电脑角色 | 安装与启动 |
| --- | --- |
| 只查看远程图库 | 安装 GUI 并配对 IndexService；本机代理默认关闭 |
| 保存原始照片/视频 | 安装独立 MediaAgent，或配置 GUI 同包代理；授权目录并保持源代理在线 |
| 同时查看并提供本机媒体 | GUI 与代理可同时运行；远程模式不自动撤销已配置的源代理 |
| 索引或模型服务器 | 部署对应服务包；认证、数据根、证书和模型端点由管理员配置 |

GUI 本地模式的“文件 → 索引服务状态”提供同包代理设置；远程模式隐藏此设置区，不能把它当作远程模式下的一键停止开关。独立代理通过托盘管理。GUI 的自动管理是按既有配置尝试启动，不是所有进程的自动角色发现或持续保活保证。

## 发布维护流程

1. 在确定提交上创建不可变版本标签；普通 Release 流水线严格构建、运行非 RuntimeComponent 测试、制作各组件包并验证两个安装器，结果先保存为草稿。
2. 离线流水线要求同一标签已有成功 CI，验证固定 runtime 和 overlay 的哈希、许可证及真实解码跳转，再补齐离线资产。
3. 验证部署、真实服务读取、资产大小与构建摘要，生成统一校验清单后才将草稿正式发布。私有仓库访问控制保持不变。
4. 文档刷新只提交 main，不移动已发布标签、不重写历史安装包；后续代码修复使用新的维护版本。服务器更新与数据库保护见[部署说明](../server/README.md)。
