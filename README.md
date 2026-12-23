# <img src="GatheringLogHelper/images/icon.png" width="48" alt=""> Gathering Log Helper

> 伐遍世界，镐不停歇

《最终幻想 XIV》国服的 Dalamud（卫月）插件，用于补全采矿工和园艺工的采集笔记，并追踪采集成就进度。

## 功能

- 按职业、版本、采集时间和素材类型筛选未登记素材，追踪双职业成就进度。
- 规划路线并自动采集，支持限时点、隐藏素材、收藏品和升华。
- 按规则清理本次采集新增的物品。

## 依赖

查看采集笔记、追踪成就和导出清单无需其他插件。

| 功能 | 依赖插件 | 说明 |
| --- | --- | --- |
| 自动采集 | GatherBuddy Reborn | 必需 |
| 自动寻路 | **Navex（推荐）** 或 vnavmesh | 自动采集时二选一 |
| 区域中转 | Lifestream | 可选，用于主城水晶传送网寻路 |

在首次引导的「环境检查」或「设置 → 集成与诊断」中任选一款寻路插件。

## 安装

1. 在卫月设置 →「自定义插件仓库」中添加以下地址并保存。

   ```text
   https://raw.githubusercontent.com/Kaede-Azura/DalamudPlugins/main/repo.json
   ```

2. 在插件安装器中搜索 **Gathering Log Helper** 并安装。

## 使用

输入 `/glh` 或直接打开插件，完成首次引导。

| 指令 | 作用 |
| --- | --- |
| `/glh` | 打开或切换窗口 |
| `/glh mini` | 切换到小窗 |
| `/glh settings` | 打开设置 |
| `/glh guide` | 回顾首次引导 |
| `/glh scan` | 刷新笔记 |
| `/glh pause` | 暂停采集 |
| `/glh resume` | 继续采集 |
| `/glh stop` | 停止采集 |

[**BSD-3-Clause license**](LICENSE)
