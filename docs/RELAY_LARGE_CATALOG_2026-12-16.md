# Relay 万张图库隔离验收

隔离环境使用已配对的来源 IndexService、账号服务和真实 Relay 传输。索引包含 10,000 条合成照片和原有测试照片，合计 10,002 张，分布在 50 个合成目录及一个根目录。51 页遍历无重复、无遗漏。关键词检索返回预期的 100 条记录。大索引载入后仍能解码测试照片，并逐字节验证视频的非零偏移分段。

本机回环实测目录枚举 363 毫秒，照片首批 280 毫秒，51 页共 13.95 秒，关键词检索 272 毫秒，照片预览和视频分段合计 799 毫秒。该数字适用于本次隔离网络和样本。当前生产 Relay 来源仍只登记了少量媒体，实际整库及公网耗时待验收。

首次验收定位到候选「已确认分类」把 SQLite 快照命令已有的事务覆盖为空。现保留调用方快照事务，分类仓库显式开启事务时仍使用自己的事务。复跑的 Relay 万张图库与分类相册快照专项共 2 项通过，原有 GUI 浏览与分页专项 11 项通过。新 Windows GUI 在独立数据根正常启动并退出。

| Release 文件 | 构建路径 | SHA-256 |
| --- | --- | --- |
| Windows GUI | `G:\picer\artifacts\relay-large-catalog-20261216\gui\Picer.App.exe` | `17DA78C1C2EBA888842870390F7176C5EEAB94440A5FD5E805F4ACA1079884A5` |
| GUI 核心程序集 | `G:\picer\artifacts\relay-large-catalog-20261216\gui\Picer.Core.dll` | `CA03E2925D6C1B7791532E295A927543BBF3CE9B0E9174142EE9D6DD1AF2032C` |
| Linux IndexService | `G:\picer\artifacts\relay-large-catalog-20261216\index\Picer.IndexService` | `9C5917AE33F7609790AC171632F8783CAED57AEBD492353CB93ECA2B766BB931` |
| IndexService 核心程序集 | `G:\picer\artifacts\relay-large-catalog-20261216\index\Picer.Core.dll` | `F61E7A461CEAB44D47F4E2FA4B448DC80E49626F01923B30D6753BCD771EBC7E` |

规模用例由 `PICER_RELAY_LARGE_CATALOG_TEST=1` 启用，执行 `PairedLocalServiceConnectorMaintainsHeartbeatAndShutsDownCleanly`。本轮候选尚未部署生产。
