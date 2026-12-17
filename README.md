# 磁盘助手（DiskAssistant）

Windows x64 本地桌面磁盘治理工具（C# / .NET 10 / WPF），全部数据在本机处理，任何敏感操作均提供备份或回收站保护，支持一键撤回。

## 直接运行

双击运行唯一正式可执行文件（已自带运行时，无需单独安装 `.NET 10`）：

- `dist\DiskAssistant.exe`

如本机尚未构建出 `dist\DiskAssistant.exe`，在项目根目录执行一次 `.\scripts\release.ps1` 即可生成。

## 核心功能

- **全盘清理**：顶部多盘容量卡片秒切与独立盘符索引缓存（支持管理员极速 NTFS MFT 扫描与后台增量更新）、6 类筛选（层级浏览 / 视频录屏 / 安装包 / AI 模型 / 近期大文件 / 单盘重复大文件）、矩形图与列表联动、右键直接展示并跳转实际文件夹（兼容 NTFS 目录联接真实目标），以及一键安全清垃圾。
- **防占 C 盘（无感搬家）**：识别录屏、聊天与剪辑软件及 `AppData` 大户，支持免管理员 6 阶段事务性目录联接搬家，以及 AI/开发工具默认下载路径改道。
- **软件卸载与深度清扫**：自动反推真实安装目录与体积，支持子进程追踪、静默卸载、强制卸载与十大域注册表/文件残留扫描清理（全量备份可恢复）。
- **还原与工具**：统一管理无感搬家、默认路径改道与卸载注册表备份的一键还原，以及扫描缓存迁移/清理。

## 标准开发流程

项目内嵌便携 `.NET 10 SDK`（位于 `.tools\dotnet`），开箱即用，统一通过 `scripts\` 下三条脚本驱动：

```powershell
# 1. 日常开发启动（Debug 秒开，不生成打包产物）
.\scripts\dev.ps1

# 2. 运行全部单元测试（通过后自动清理 .test-data 沙盒）
.\scripts\test.ps1

# 3. 正式发版（自动单测 -> 原地更新 dist\DiskAssistant.exe -> UI 冒烟验收）
.\scripts\release.ps1
```

需要递增版本号时，可传入 `-Version` 自动更新 [Directory.Build.props](file:///f:/AI-AGENT/磁盘清理/Directory.Build.props)：

```powershell
.\scripts\release.ps1 -Version 0.6.1
```

## 目录结构

| 目录 / 文件 | 用途 |
| :--- | :--- |
| `src\DiskAssistant.Core\` | 扫描引擎、文件分析、安全守卫、搬家与卸载核心逻辑 |
| `src\DiskAssistant.App\` | WPF 界面、矩形图控件与交互逻辑 |
| `tests\DiskAssistant.Tests\` | 自动化单元测试套件 |
| `scripts\` | 统一开发、测试与发版脚本（`_env.ps1` / `dev.ps1` / `test.ps1` / `release.ps1`） |
| `dist\` | 唯一正式交付输出目录（`DiskAssistant.exe`，不入 Git） |
| `docs\archive\` | 早期需求调研与阶段设计归档文档 |
| `AGENTS.md` | AI 协作与工程规范常驻规则 |
| `DiskAssistant.sln` / `Directory.Build.props` | 解决方案与全仓统一编译配置、版本真源 |
