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

## 生产公网整库数据面验收

经用户授权，将本机已授权来源的 8,603 张照片、529 段视频登记到既有生产 Relay 来源。登记前逐条核对本机文件大小和修改时间，缺失及变化均为 0。目标索引 SQLite 在线备份为 `G:\picer\artifacts\relay-full-production-20261216\relay-before.db`，通过 `quick_check`。先用同步接口登记，再使用索引项目的事务批量写入方法完成整库登记，复用已登记路径的 ID。

公网 Relay 共读出 16 个目录。照片 44 页、视频 3 页，路径集合分别与授权索引完全一致。目录枚举 3.08 秒，照片首批 4.11 秒，遍历全部照片 73.00 秒、全部视频 6.74 秒，两次关键词查询合计 2.34 秒。经限定两份文件的临时读取代理，抽样原图 SHA-256 和视频在 160 KiB 偏移处的 128 KiB 均与本机文件一致，合计用时 19.15 秒。临时代理随探针结束退出。

正式 GUI 通过设备选择、目录和照片列表加载、搜索 `DXXT7429`、只读操作隔离及返回原图库。索引目录可持续浏览，抽样原件验证使用临时读取代理。本机 Relay 来源尚未接入常驻原件读取代理。
