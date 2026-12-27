# Sim Optimizer · 模拟优化器

**0.1.0 测试版**，仅适用于 Windows x64 上的《工业队长》0.8.9 build 640。

本模组将机器更新、供电和物流交接合并处理，跨模拟步复用运输网络状态，减少大工厂的重复计算。车辆仍按游戏原有的寻路顺序和搜索预算运行。三倍速下，车辆位置和工厂动画随每次画面更新刷新。实际效果取决于工厂布局、车辆活动和硬件。

## 安装与停用

1. 先备份存档并完全退出游戏。
2. 手动安装请从 Releases 下载 **SimOptimizer-0.1.0-win-x64.zip**。GitHub 自动生成的 Source code 压缩包供开发者使用。
3. 解压到 `%APPDATA%\Captain of Industry\Mods\`，确认能直接找到 `Mods\CoISimProfiler\manifest.json`。如已通过游戏内浏览器安装，请避免同时保留手动安装的副本。
4. 在读档界面的 **Mods & DLCs** 勾选 **Sim Optimizer**，先用存档副本试运行。原存档用到的其他模组请继续保留。

停用时在读档界面取消勾选即可。模组不会向存档添加实体。更新或移除文件前需要完全退出游戏，以便释放原生库。

## 兼容性与排查

可以单独使用。ATD、Cheat++ 和自动林场均为可选模组。ATD 兼容层只识别已适配的 0.15.6、0.15.7、0.15.8 构建。遇到未知版本或 ATD 挂钩冲突时，跳过相关加速。游戏版本不匹配或核心方法冲突可能让整个优化器停用。

查看 `%APPDATA%\Captain of Industry\Logs` 中最新日志。出现 `[CSL] Live optimizer enabled for b640` 表示核心已启用。未使用 ATD 时显示 `ATD=inactive` 属正常现象。若看到 `Live optimizer unavailable`，请检查游戏版本、模组冲突和 [Microsoft Visual C++ v14 x64 运行库](https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist)。

反馈时请附上游戏构建号、模组版本、模拟倍速、复现步骤及隐去个人路径的相关日志。对比性能时保持存档起点、镜头和倍速一致。本版的测试覆盖离线加载、兼容与卸载，无法保证具体帧率或单步耗时。

## 技术与授权

模组使用 Harmony、反射和动态代码，调用随包发布的两个 Windows x64 原生库。详见[构建说明](BUILDING.md)。本项目免费分发，与 MaFi Games 无官方隶属关系。[MITNC-1.0](LICENSE) 仅适用于 CoISimLab 原创部分，明确排除全部 MaFi Games 材料及第三方组件。Harmony 保留[原 MIT 许可](Harmony-LICENSE.txt)。另见[权属说明](NOTICE.txt)和[官方模组政策](https://coigame.com/Legal/Modding-Policy)。
