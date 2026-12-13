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
| [cs2-local-test-assistant](cs2-local-test-assistant/SKILL.md) | 检查 Windows 环境，运行回归、构建、备份试装或生成日志摘要 |
| [cs2-asset-creator](cs2-asset-creator/SKILL.md) | 生成参数化公交站亭，准备静态道具的游戏导入清单 |
| [blender-3d-artist](blender-3d-artist/SKILL.md) | 生成透明背景的四视角棚拍预览 |
| [pbr-material-artist](pbr-material-artist/SKILL.md) | 核对数据贴图并打包约定为 ORM 的 RGB 通道 |
| [game-trailer-maker](game-trailer-maker/SKILL.md) | 按镜头清单裁切并拼接横竖屏 MP4 |
| [github-project-manager](github-project-manager/SKILL.md) | 分仓核对提交、工作树差异和模组兼容关系 |

## 在 Windows 上测试批量删除

下载或检出包含本目录的完整分支，在仓库内双击 [LocalTest.cmd](cs2-local-test-assistant/scripts/LocalTest.cmd)。无需把技能目录复制到游戏 Mods 目录。使用 Python 3.9+、PowerShell 7 与 .NET 8 SDK。完整构建另需 Node.js 18+、npm、游戏安装目录及项目所需程序集。

|菜单|动作|
|---|---|
|1|检查环境与文件路径，输入包含 Cities2_Data 的游戏根目录|
|2|运行独立测试与删除回归|
|3|构建 UI 和 DLL，执行完整测试，不安装|
|4|确认后重新构建和测试，备份并试装。先关闭游戏并检查订阅版冲突|
|5|读取当前用户 Player.log，只显示关键词计数|
|6|退出|

测试助手在当前工作副本运行项目原有脚本。UI 输出到 dist/_ui_stage。试装日志中 Backup / recovery 指向本次临时目录，已有安装会保留在 previous 子目录。仅处理带项目归属标记且 DLL 哈希一致的旧版。首次安装没有旧版备份。详细检查、命令行与恢复步骤见[本地测试助手](cs2-local-test-assistant/SKILL.md)。此处的自动化测试使用临时目录模拟安装，仍需在 Windows 和游戏中验证。

## 从仓库根目录运行

使用 Python 3.9+。前两个命令只读当前仓库，第三个命令用临时合成数据测试版本、帧时间、两种词典和视频对比。视频及完整测试需要 NumPy、FFmpeg 6+ 和 ffprobe。

```sh
python3 .agents/skills/mod-release-manager/scripts/check_versions.py MarqueeDelete
python3 .agents/skills/game-localization/scripts/check_locale.py MarqueeDelete/Localization.cs
python3 .agents/skills/tests/test_checks.py
```

第三批的 9 项独立测试需要 Git、Pillow、Blender 4.3 和支持 libx264 的 FFmpeg 6+（含 ffprobe）。全部使用临时目录和合成数据，不会部署到游戏。

```sh
python3 -B .agents/skills/tests/test_workflows.py
```

## 建议流程

- 开始工作先核对版本与上次未验证项。复现问题时保留同存档、同镜头、同一操作的基线和候选版。
- 帧时间 CSV 用于检查性能，录屏用于定位视觉差异，游戏日志用于核对实体变化。合成测试通过只能证明工具在这些样例上工作。
- 交付前核对汉化、版本号、暂存产物和回滚方案。界面状态由 game-ui-designer 负责，系列封面与图标由 mod-visual-identity 负责。

优先使用本地工具。Figma 和 fal 均为可选服务。检查脚本无需第三方账户。不要把存档、游戏程序集、原始日志、私人录屏或凭据放进公开仓库。
