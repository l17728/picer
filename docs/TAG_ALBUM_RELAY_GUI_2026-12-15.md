# 标签确认与 Relay 主窗口浏览

Release 候选包含 `1f27f44` 和 `81ad24b`。GUI 使用 Windows x64 Release，IndexService 使用 Linux x64 自包含 Release。生产入口切换及跨设备生产验收待执行。

| 文件 | 构建路径 | SHA-256 |
| --- | --- | --- |
| GUI 启动器 | `G:\picer\artifacts\relay-main-catalog-20261215\gui\Picer.App.exe` | `947E6C6CA24DAA0544926727D28D71A2531B19647F7B9BD890763868614434B0` |
| GUI 程序集 | `G:\picer\artifacts\relay-main-catalog-20261215\gui\Picer.App.dll` | `991BD252619AFDBC83F04366987FAC8A7EC8D4C82BF2CDAA03A483C6E5A91BD8` |
| IndexService 启动器 | `G:\picer\artifacts\relay-main-catalog-20261215\index\Picer.IndexService` | `9C5917AE33F7609790AC171632F8783CAED57AEBD492353CB93ECA2B766BB931` |
| IndexService 核心库 | `G:\picer\artifacts\relay-main-catalog-20261215\index\Picer.Core.dll` | `2877AC20554DD243529FE7814E1E3D5A3C0AC28E9DE6E2B84B1B3EDD8A40E253` |

## 标签

「标签与相册」随照片选择加载建议。规则使用已索引的 GPS、尺寸、构图和拍摄时间，并合并该照片已完成的视觉分析中的场景、活动、物体和搜索词。该读取按照片 ID 和分析状态筛选。已拒绝或已绑定的标签会被过滤。选择照片时没有周期调度或模型请求。

接受建议后，在同一数据库事务写入标签、同名相册和照片关联。服务模式先提交元数据再加载相册目录。分类浏览在「人物与主体 → 用户标签」显示这些标签及关联照片。大模型提议的动态分类通过现有审核入口发布。通过审核后的新节点可在代表照片匹配前显示。

## Relay

主窗口可通过「切换为设备索引（Relay）」选择已授权设备。该视图支持目录、搜索和媒体浏览，原图库可从顶部按钮返回。索引编辑操作仅从原图库进入。

Windows Release 已在独立数据根启动并正常退出，校验使用包内运行时。标签相册与 Relay 连接器回归共 6 项通过。GUI 浏览和分页用例首次合跑有两个超时，拆出复测后两项均通过。

## 2026-12-16 部署前检查

最终源码的 GUI 浏览和分页回归整组复跑，11 项全部通过。以 `4cabdf287400` 构建了 Windows 索引服务与 Linux 部署包，并验证 Windows 服务可在隔离数据根启动和监听。生产索引服务和原 GUI 仍在运行。生产分类只读快照有 3,026 项成功、4 项已分析未归类、41 项失败、4 项已领取、5,528 项待处理。服务器可用空间约 8.1 GiB，数据库相关文件约 3.27 GiB。

| 文件 | 构建路径 | SHA-256 |
| --- | --- | --- |
| Windows x64 自包含 Release | `G:\picer\artifacts\relay-production-preflight-20261216\index-win-x64\Picer.IndexService.exe` | `95239021B2EABF4394362E609BAA18A679B8F4CBC47D5BCA6371B5772D3CF6B7` |
| Linux x64 单文件 Release | `G:\picer\artifacts\relay-production-preflight-20261216\20261215T165849304Z\publish\Picer.IndexService` | `F35F92B4F9BCD242880D94F9B5C542FC523A79969165D134795D80962A6DBFD2` |
| Linux 部署包 | `G:\picer\artifacts\relay-production-preflight-20261216\picer-index-20261215T165849304Z.zip` | `531FDD144B65F265B9565DA5CA7432A08CD81F29483528609153CA661DB856A4` |

## 2026-12-16 生产部署与验收

Linux 首次因空间门槛停止。最旧的部署备份压缩后通过逐文件比对和 SHA-256 复查，归档为 `/opt/picer-index.backup-20261215T015128987Z.tar.gz`。随后部署 `20261215T171548246Z`，源码 `ed50e815b42f`，单文件 Release 位于 `G:\picer\artifacts\relay-production-deploy-20261216\20261215T171548246Z\publish\Picer.IndexService`，SHA-256 为 `347B1AE7867D8160709E0CFAD1DE3C9DF3CAD19FBF82D217DE924B6F39F39840`。五库停写快照和旧服务程序位于 `/opt/picer-index.backup-20261215T171548246Z`。部署后健康、版本和分类原作业续跑通过。

Windows 来源服务已切到上表所列 Release，进程 9296，停写备份位于 `G:\PicerData\backups\relay-upgrade-20261216-012108`。开始菜单已指向新版 GUI，生产窗口进程 15184。通过实际窗口验证 Relay 设备选择、目录、照片列表、视频 `DXXT7429` 列表、写入隔离和返回原图库。网关只读复核通过照片和视频搜索、人物列表以及视频详情。本轮沿用此前仅登记一张照片和一段视频的生产来源。

自动校准已在生产运行。验证集有 12 个独立负样本来源组，测试集有 6 个，未达到测试集 10 个组的门槛，阈值保持 0.415。
