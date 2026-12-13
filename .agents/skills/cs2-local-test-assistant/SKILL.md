---
name: cs2-local-test-assistant
description: 使用 Windows 本地环境检查、构建、测试或备份安装 bulk-delete-city2 的 MarqueeDelete，收集 Player.log 脱敏计数。适用于一键测试、部署前核对、失败恢复和实机反馈。
---

# 本地试装与验证

1. 仅用于已核对的 MarqueeDelete 工作副本。先检查 build.ps1、install.ps1、ui/package.json、tests/run_tests.ps1 与项目说明。确认安装脚本仍从 USERPROFILE 推导目标，使用 .marqueedelete-owned 和 verification.json。脚本会执行项目代码，先审查来源。若安装契约变化，先适配再运行。
2. 在仓库根目录打开 PowerShell 7。确认 Python 3.9+、.NET 8 SDK、Node.js 18+、npm 及目标游戏版本。以下为仓库版路径，单独安装技能时将 $tool 改为本技能目录中的 scripts/local_test.py。

~~~powershell
$tool = '.agents/skills/cs2-local-test-assistant/scripts/local_test.py'
$game = 'D:\steam\steamapps\common\Cities Skylines II'
python $tool check --game $game
~~~

check 只列路径与工具缺口，不验证版本号。若仓库根目录不同，添加 --project 指向包含 Mod.cs 的目录。退出码 2 表示依赖或操作失败。按任务选用以下单条命令，避免重复构建。

|动作|命令|实际影响|
|---|---|---|
|离线测试|python $tool offline|运行独立测试、删除回归和版本检查，无需游戏目录|
|完整构建与检查|python $tool build --game $game|重装本项目 UI 依赖，写入暂存区、构建 DLL、执行 Cecil 和回归测试|
|授权试装|python $tool install --game $game|重复完整构建和检查，通过后备份并替换本地模组|
|日志摘要|python $tool logs|只输出行数、替换字符统计和关键词计数，可加 --log 指向副本|

3. 默认不安装。仅在用户要求试装时关闭游戏，确认没有同名订阅版。使用存档副本。安装阶段以临时 USERPROFILE 调用仓库安装脚本，核验 DLL 哈希、标记、证据与 UI，拒绝未识别或被改动的旧 DLL。记录 Backup / recovery 路径。旧版保存在该目录的 previous 内，替换失败时尝试恢复。安装过程勿启动游戏或并发运行。
4. 手动回滚时先关闭游戏，确认该次备份的版本和哈希，将新目录移出 Mods，再把 previous 恢复到 Mods/MarqueeDelete。若备份缺失或状态不明，先保留两侧副本并核对，避免覆盖。首次安装没有 previous。
5. 在测试城市中依次验证笔刷预览、保护对象、确认删除、单步与连续撤回、路口连通及换档。退出后按会话核对日志与录屏。关键词数量不能单独判定故障。分别报告预检、构建、试装、实机、回滚位置和下一步。只按用户明确要求传出审核过的摘要。
