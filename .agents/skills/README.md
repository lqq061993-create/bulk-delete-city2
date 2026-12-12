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
| [cs2-performance-audit](cs2-performance-audit/SKILL.md) | 对比笔刷预览和撤回两次采样的帧耗时，找出最长连续超时段 |
| [mod-release-manager](mod-release-manager/SKILL.md) | 核对四处版本、脚本默认值和文档，列出发布风险与下一步 |
| [game-localization](game-localization/SKILL.md) | 扫描 Localization.cs 中英文字典或比较两份扁平 JSON |
| [visual-regression-test](visual-regression-test/SKILL.md) | 比较对齐录屏中主路区域的亮度，定位疑似闪烁帧 |
| [project-memory](project-memory/SKILL.md) | 交接上次修改，区分源码、构建、发布与实机状态 |
| [mod-visual-identity](mod-visual-identity/SKILL.md) | 设计模组系列封面与小尺寸图标，检查辨识度和双语排版 |

## 从仓库根目录运行

使用 Python 3.9+。前两个命令只读当前仓库，第三个命令用临时合成数据测试版本、帧时间、两种词典和视频对比。视频及完整测试需要 NumPy、FFmpeg 6+ 和 ffprobe。其他新增脚本只用标准库。

```sh
python3 .agents/skills/mod-release-manager/scripts/check_versions.py MarqueeDelete
python3 .agents/skills/game-localization/scripts/check_locale.py MarqueeDelete/Localization.cs
python3 .agents/skills/tests/test_checks.py
```

## 建议流程

- 开始工作先核对版本与上次未验证项。复现问题时保留同存档、同镜头、同一操作的基线和候选版。
- 帧时间 CSV 用于检查性能，录屏用于定位视觉差异，游戏日志用于核对实体变化。合成测试通过只能证明工具在这些样例上工作。
- 交付前核对汉化、版本号、暂存产物和回滚方案。界面状态由 game-ui-designer 负责，系列封面与图标由 mod-visual-identity 负责。

优先使用本地工具。Figma 和 fal 均为可选服务。检查脚本无需第三方账户。不要把存档、游戏程序集、原始日志、私人录屏或凭据放进公开仓库。
