# 批量删除 · 模组与美术技能

在支持仓库技能的工具中打开本分支，按名称调用。也可以在对应目录打开 SKILL.md 查看工作步骤。每个目录可以单独复用，脚本路径相对该技能目录。技能不会随游戏启动，也不会自动部署模组。

| 技能 | 示例请求 |
| --- | --- |
| [cs2-mod-development](cs2-mod-development/SKILL.md) | 追踪自由笔画的预览数量与提交数量为什么不同 |
| [cs2-regression-testing](cs2-regression-testing/SKILL.md) | 验证支路撤回是否造成主路短暂消失，分开记录离线与实机结果 |
| [cs2-log-analyzer](cs2-log-analyzer/SKILL.md) | 用本地 Python 3 分析日志副本，区分预览等待与撤回中断 |
| [game-asset-pipeline](game-asset-pipeline/SKILL.md) | 做一套站亭资产，在 Blender 中检查面数和贴图 |
| [game-ui-designer](game-ui-designer/SKILL.md) | 做中英文筛选面板，补齐部分预览和只读状态 |
| [game-vfx-artist](game-vfx-artist/SKILL.md) | 制作笔刷覆盖层原型，验证叠加亮度和退出清理 |

优先使用本地工具。Figma 可用于可编辑设计稿，fal 可用于可选的粗模生成。两个脚本均只读本地输入，无需第三方账户。不要把存档、游戏程序集、原始日志或凭据放进公开仓库。
