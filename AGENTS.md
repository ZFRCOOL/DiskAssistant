# DiskAssistant（磁盘助手）项目工程铁律

本项目为 Windows x64 桌面应用（.NET 10 + WPF），使用根目录 `DiskAssistant.sln` 与 `Directory.Build.props` 管理统一构建与版本号，便携 SDK 位于 `.tools/dotnet`。

## 不可违背的工程规范

1. **唯一正式交付出口**：
   - 唯一允许交付给用户直接运行的程序路径为：`dist\DiskAssistant.exe`（自包含单文件 Release 版本）。
   - **严禁**在 `artifacts\` 或任何其他位置按功能名新建发布文件夹。
   - **严禁**让用户直接运行 `bin\Debug\` 或 `bin\Release\` 下的编译中间产物。

2. **改动交付闭环**：
   - 凡修改 `src\` 下任何代码或界面，向用户交付前**必须**执行：
     ```powershell
     .\scripts\release.ps1
     ```
   - 该脚本会自动完成「全部单元测试 → 打包并原地覆盖更新 `dist\DiskAssistant.exe` → UI 无头冒烟验收」，保证用户双击 `dist\DiskAssistant.exe` 始终是最新代码。

3. **工作区零垃圾原则**：
   - 禁止在工作区残留一次性调试脚本、测试截图或含本机隐私路径的报告。
   - 临时测试数据仅允许在 `.test-data\` 中生成，并由 `scripts\test.ps1` 与 `DiskAssistant.Tests` 在通过后自动清理。

4. **版本真源与 Git 提交规范**：
   - 版本号唯一真源为根目录 `Directory.Build.props` 中的 `<Version>`（可通过 `.\scripts\release.ps1 -Version x.y.z` 更新）。
   - Git 提交信息统一采用约定式前缀（`feat:` / `fix:` / `refactor:` / `chore:` / `docs:`）配简明简体中文摘要。
   - 严禁向 Git 提交 `dist/`、`artifacts/`、`.tools/`、`.test-data/`、`bin/`、`obj/` 及大于 5 MB 的大文件（已由 `.githooks/pre-commit` 拦截）。

## 标准开发命令

| 场景 | 命令 | 说明 |
| :--- | :--- | :--- |
| 日常开发秒开调试 | `.\scripts\dev.ps1` | 1～2 秒启动 Debug 界面，不打大包；可透传 `--tab uninstall` 等参数 |
| 运行全部单元测试 | `.\scripts\test.ps1` | 自动准备夹具、跑完单测并在通过后清理 `.test-data\` |
| 正式发版与更新主程序 | `.\scripts\release.ps1` | 单测 + 自包含单文件打包至 `dist\DiskAssistant.exe` + UI 冒烟验收 |
