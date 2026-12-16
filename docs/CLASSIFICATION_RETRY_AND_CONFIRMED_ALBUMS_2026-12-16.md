# 模型断连重试与已确认分类相册

IndexService 识别已部署 MediaAgent 返回的模型 HTTP 500、502、503、504，以及新版代理报告的连接错误。模型暂时不可用时在既有三次尝试范围内延后两次重试，间隔分别为 60 秒和 120 秒。429 保留原有较短退避。服务会在后台处理其余可领取项。

「我的相册 → 已确认分类」从当前有效的人工确认记录生成。分类窗口提交决定成功后刷新相册目录。手工撤销或拒绝后，照片从对应的派生相册移除。派生相册在浏览时计算，依据是人工确认记录。

| 构建 | Release 路径 | SHA-256 |
| --- | --- | --- |
| Windows GUI | `G:\picer\artifacts\classification-model-retry-20261216\gui\Picer.App.exe` | `B0C810D6AE220276087A6B5BA261F57B408A6B6B1089EF31214D9A7900D60BC1` |
| GUI 程序集 | `G:\picer\artifacts\classification-model-retry-20261216\gui\Picer.App.dll` | `0A7BAF25F3DDED730B2E493E6F041B5E20D4AE14906AF3A25FB6849A68384A47` |
| Linux IndexService | `G:\picer\artifacts\classification-model-retry-20261216\index\Picer.IndexService` | `9C5917AE33F7609790AC171632F8783CAED57AEBD492353CB93ECA2B766BB931` |
| IndexService 核心库 | `G:\picer\artifacts\classification-model-retry-20261216\index\Picer.Core.dll` | `06AF8283F5A891BF04F902A7358D2D6BC4375BE66B4FD9C5EAB4B0FD6981FE57` |
| Windows MediaAgent | `G:\picer\artifacts\classification-model-retry-20261216\agent\Picer.MediaAgent.exe` | `ED55C04F8ACB6ED500CDC088D447B0B09C81E7A18751E14086C80D8F255D375A` |
| MediaAgent 程序集 | `G:\picer\artifacts\classification-model-retry-20261216\agent\Picer.MediaAgent.dll` | `B54A7523AE193A708694FC861AC3A1CE5CA972676EC0EC6BF2471DF11FD1EE55` |

五项定向回归通过，覆盖短暂断连后的等待重试、输出截断以及确认、重分类和拒绝后的相册投影。三项 Release 均通过严格构建。GUI 已在隔离数据根验证正常启动、窗口响应和正常退出。生产服务、驻留代理和 GUI 尚未切换。
