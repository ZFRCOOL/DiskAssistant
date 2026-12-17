# GitHub 参考项目与新手交付标准

调研日期：2026-11-14。已核对仓库元数据、README，并抽读部分核心代码。未安装、执行清理或完成安全审计；项目自己的安全宣传不作为验证结果。

## 优先参考

新增核心需求：类似 Geek 的软件卸载与注册表残留清理。首要参考增加 [BCUninstaller](https://github.com/BCUninstaller/Bulk-Crap-Uninstaller)：C#，仓库声明 Apache-2.0，README 说明支持多种卸载器、批量卸载和残留清理。已核对 README 与仓库元数据，未验证运行或模块集成；控制台源码读取遇到网络错误，本轮不据此断言其 API 可直接使用。README 同时显示寻找维护者，实际采用前需评估维护情况和依赖。

[Geek 官方功能页](https://geekuninstaller.com/?lang=en)可作为简洁卸载交互参考，但其功能宣传不构成我们对任意软件卸载无风险的保证。

新优先顺序：BCUninstaller 参考卸载与残留处理；Kleaner 参考解释与执行边界；BleachBit 参考应用缓存规则。独立简化的新手界面仍是产品主要工作。注册表清理仅限本次卸载的软件残留，具体范围与验收见更新后的 MVP 方案。

| 项目 | 借鉴内容 | 限制 |
| --- | --- | --- |
| [Kleaner](https://github.com/Swaksm/Kleaner) | 最接近需求：用途、后果、分类建议、缓存白名单、预览和日志；Tauri/Rust | 新项目，创建于 2026-10-13，查询时 6 stars；功能广且默认不勾选，不等于新手一键流程已验证 |
| [DIMD](https://github.com/GongyiChuren/dont-infringe-on-my-disk) | Electron/React/TypeScript；中文用途解释、快速扫描、AI 失败时规则回退 | README 明确不执行删除，需要用户在应用外处理；创建于 2026-07-17，查询时 4 stars |
| [BleachBit](https://github.com/bleachbit/bleachbit) | 应用清理规则、缓存与用户数据分离、预览执行流程 | 需要用户选择规则，不能全选规则作为我们的一键清理；主程序与规则声明 GPL-3.0-or-later |
| [WinDirStat](https://github.com/windirstat/windirstat) | 扫描统计、逻辑大小与占用空间、硬链接与不完整扫描表达 | 面向分析和人工判断，主界面复杂；程序声明 GPL v3 或后续版本 |
| [Czkawka / Krokiet](https://github.com/qarmin/czkawka) | 可复用核心的模块划分、大文件和重复检测 | 重复文件需要用户判断，延后到 MVP 之后；当前 README 推荐 Krokiet，旧 GTK 前端不再发布新二进制 |

[CleanmgrPlus](https://github.com/builtbybel/CleanmgrPlus) 也进行了核对，但 README 明确主程序闭源，不能因为位于 GitHub 就当作开源底座。仓库最后推送为 2024-05-18，可参考交互和使用 Windows 自带能力的思路。

## 代码层发现

1. Kleaner 的 [guard.rs](https://github.com/Swaksm/Kleaner/blob/main/src-tauri/src/guard.rs) 将永久删除限制到允许根目录内部，检查绝对路径、父目录跳转及重解析点，并有目录联接等测试。值得参考这种独立执行边界；抽读不代表已验证所有调用方或并发路径替换问题。
2. Kleaner 的 [cleaners.json](https://github.com/Swaksm/Kleaner/blob/main/src-tauri/cleaners.json) 为规则提供用途、原因、后果、路径和进程条件。但部分规则的影响写成 Nothing，不能照搬为无风险承诺。
3. DIMD 的 [analysis.ts](https://github.com/GongyiChuren/dont-infringe-on-my-disk/blob/main/src/shared/analysis.ts) 用路径 token 的 includes 判断类别，并将 download 和 archive 标为 low。推论：适合辅助推荐，不能直接升级为自动删除许可。例如含 cache 字样的个人目录可能先于个人目录规则命中缓存分类。
4. BleachBit 的 [Edge 规则](https://github.com/bleachbit/bleachbit/blob/master/cleaners/microsoft_edge.xml) 将 cache、cookies、session、site_data、passwords 等区分为独立选项。我们只选择经验证的缓存子集，不能把所有浏览器数据视为垃圾。

## 复用判断

推荐当前保持独立 C#/WPF 小型实现，参考 Kleaner 的规则与执行边界、BleachBit 的应用分类、DIMD 的中文解释方式。直接 fork Kleaner 可作为备选，但要先审查清理执行链、测试和依赖，再决定是否值得接受 Tauri/Rust 工具链；目前没有足够证据直接推荐作为生产底座。

许可证只记录仓库声明，不在本阶段复制代码：Kleaner 主代码 MIT，社区规则另有 CC BY-SA 4.0 声明；DIMD MIT；BleachBit 和 WinDirStat 有 GPL 声明；Czkawka 按模块核对。实际复用时逐文件确认声明和依赖。

## 产品收敛

「一键」定义为软件自动完成技术判断、路径选择和执行编排，用户只确认可理解的影响。

打开自动检查 → 展示「建议清理 X，主要为可重新生成的缓存」和影响 → 点击「清理推荐项」→ 一次确认 → 显示完成、跳过和剩余空间。

首页不用聊天框、路径树或大量复选框作为必经步骤。未知数据、个人文件、模型、开发环境、回收站和系统深度清理不纳入默认批次。清不出足够空间时如实说明，提供可选「查看大文件」，不为追求数字扩大删除范围。

首版候选规则只覆盖浏览器缓存、来源已验证的应用临时残留和 pip 缓存；每条适配器验证后才启用。优先保障没有 Python 的普通电脑也能使用。规则离线可用，AI 是后续可选说明增强，不要求新手提供 API Key。

具体验收已同步到 [MVP 方案](mvp-proposal.md)：干净系统启动、标准流程最多两次点击、5 名新手中至少 4 名独立完成、保护数据不变、故障可理解、清理统计真实。这些是计划验收标准，尚未执行。
