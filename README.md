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
| 自动寻路 | **Navex（推荐）** 或 vnavmesh | 至少启用一个 |
| 区域中转和回服 | Lifestream | 可选，用于田园郡中转和同大区返回原服 |

只有一个寻路插件可用时会自动选用，两者都可用时默认使用 Navex。

## 安装

1. 在卫月设置 →「自定义插件仓库」中添加以下地址并保存。

   ```text
   https://raw.githubusercontent.com/Kaede-Azura/DalamudPlugins/main/repo.json
   ```

2. 在插件安装器中搜索 **Gathering Log Helper** 并安装。

## 使用

输入 `/glh` 或直接打开插件，完成首次引导。

选择「仅预览」时，采集结束后可在「开始采集」左侧点「清理预览」。核对清单后点「一键清理」，确认后按清单执行。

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
| `/glh status` | 记录当前状态并显示诊断摘要 |

## 导出诊断日志

在「设置 → 集成与诊断 → 调试日志」点击「一键导出日志」，GLH 会再记录一次当前状态，并将当前日志和仍有效的备份打包到 `pluginConfigs/GatheringLogHelper/exports/`。