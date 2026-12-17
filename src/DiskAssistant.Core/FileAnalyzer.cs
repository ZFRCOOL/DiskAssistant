namespace DiskAssistant.Core;

public record FileAssessment(string Purpose, string Verdict, string Impact, string Evidence, string Action);

public static class FileAnalyzer
{
    public static FileAssessment Analyze(string path, bool directory, IReadOnlyList<InstalledApp>? applications = null, IReadOnlyList<string>? contents = null, IReadOnlyList<string>? directoryNames = null)
    {
        var parts = path.Split('\\', '/');
        bool Has(string part) => parts.Contains(part, StringComparer.OrdinalIgnoreCase);
        var extension = directory ? "" : System.IO.Path.GetExtension(path).ToLowerInvariant();
        bool Under(string root) => !string.IsNullOrWhiteSpace(root) && path.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        bool AtOrUnder(string root) => !string.IsNullOrWhiteSpace(root) && (Under(root) || path.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var name = System.IO.Path.GetFileName(path);
        if (!directory && name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)) return new("Windows 休眠数据", "通过系统设置处理", "用于休眠等系统功能。关闭休眠会影响相应功能，系统会管理此文件。", "文件名为 hiberfil.sys。", "确认是否需要休眠，再通过 Windows 设置或系统工具调整。");
        if (!directory && (name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) || name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))) return new("Windows 虚拟内存文件", "建议保留", "删除或不当缩小可能影响内存不足时的稳定性。", "匹配系统虚拟内存文件名。", "通过 Windows 高级系统设置管理。");
        if (AtOrUnder(windows) || Has("System Volume Information") || Has("$RECYCLE.BIN") || Has("Recovery") || Has("WindowsApps") || Has("$WINDOWS.~BT") || new[] { "pagefile.sys", "hiberfil.sys", "swapfile.sys" }.Contains(System.IO.Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            return new("Windows 系统、恢复或系统管理数据", "建议保留", "直接删除可能影响系统启动、恢复或正常运行。", "位于系统管理位置或匹配系统文件名称。", "通过 Windows 存储设置或对应系统功能处理。");
        if (Has(".git")) return new("Git 版本历史与仓库数据", "建议保留", "删除会丢失本地提交、分支或版本历史。", "路径包含完整的 .git 目录段。", "先确认仓库已备份。");
        if (new[] { ".gguf", ".safetensors", ".ckpt", ".onnx", ".pt", ".pth" }.Contains(extension) || (Has(".ollama") && Has("models")) || (Has("huggingface") && Has("hub")) || (Has("modelscope") && (Has("hub") || Has(".cache"))) || (Has(".cache") && Has("whisper")))
            return new("AI 模型权重或模型下载数据", "按需删除", "删除会使相应模型不可用，再次使用需重新下载，可能耗费大量时间和流量。", "根据模型扩展名或常见模型仓库结构识别。", "确认不再使用后，通过对应 AI 工具管理模型。");
        if (Has("node_modules") || Has(".venv") || Has("venv") || Has("site-packages"))
            return new("项目依赖或 Python 运行环境", "建议保留", "删除后对应项目或 AI 工具可能无法运行，需要重新安装依赖。", "路径匹配完整的依赖或环境目录名。", "确认所属项目和依赖清单后再决定。");
        if (Has(".nuget") && Has("packages")) return new(".NET 开发依赖缓存", "按需删除", "后续编译需要重新下载依赖，离线构建可能失败。", "路径匹配 .nuget/packages 结构。", "关闭开发工具后，通过包管理工具清理。");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var systemDrive = System.IO.Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var pip = System.IO.Path.Combine(local, "pip", "Cache");
        if (AtOrUnder(pip)) return new("Python 包下载缓存", "可清理缓存", "后续安装包时需要重新下载，已安装的包通常保持可用。", "匹配当前用户的 pip 标准缓存位置。", "使用缓存清理入口，执行前重新检查目标。");
        if ((Under(System.IO.Path.Combine(local, "Google", "Chrome", "User Data")) || Under(System.IO.Path.Combine(local, "Microsoft", "Edge", "User Data"))) && (Has("Cache") || Has("Code Cache") || Has("GPUCache")))
            return new("浏览器网页或编译缓存", "可清理缓存", "关闭浏览器后可清理，首次加载网页可能变慢。", "路径同时匹配浏览器配置和缓存目录段。", "通过缓存清理入口处理，保留会话与个人数据。");
        if (AtOrUnder(System.IO.Path.Combine(local, "NVIDIA", "DXCache")))
            return new("NVIDIA DirectX 着色器缓存", "可清理缓存", "下次运行游戏或图形应用时会按需重新编译，使用中的文件会自动跳过。", "匹配当前用户 NVIDIA DXCache 缓存目录。", "通过缓存清理入口处理，无需手动结束显卡进程。");
        if (AtOrUnder(System.IO.Path.Combine(programData, "NVIDIA Corporation", "NVIDIA App", "UpdateFramework", "ota-artifacts")))
            return new("NVIDIA 驱动与应用更新安装包残留", "可清理缓存", "删除已下载的旧版驱动或更新安装包，不影响当前已安装的显卡驱动。", "匹配 NVIDIA App ota-artifacts 安装包缓存目录。", "使用缓存清理入口直接清理。");
        if (AtOrUnder(System.IO.Path.Combine(local, "Temp")))
            return new("当前用户临时文件缓存", "可清理缓存", "仅清理超过 1 天且未被占用的临时文件，正在运行的应用临时数据会保留。", "位于当前用户 Temp 临时目录。", "使用缓存清理入口处理过期临时文件。");
        if (AtOrUnder(System.IO.Path.Combine(local, "npm-cache")))
            return new("Node.js npm 下载缓存", "可清理缓存", "后续安装 npm 包时可能需要重新下载，已安装项目依赖不受影响。", "匹配当前用户 npm-cache 标准目录。", "使用缓存清理入口处理。");
        if (AtOrUnder(System.IO.Path.Combine(local, "JianyingPro", "User Data", "Cache")))
            return new("剪映预览与渲染缓存", "可清理缓存", "关闭剪映后可清理预览缓存，保留草稿箱、工程文件和个人素材。", "匹配剪映 User Data\\Cache 目录。", "关闭剪映后通过缓存清理入口处理。");
        if (AtOrUnder(System.IO.Path.Combine(systemDrive, "Autodesk", "WI")))
            return new("Autodesk 安装解压残留", "可清理缓存", "联网安装器解压留下的临时安装包，不影响已安装完成的 Autodesk 软件。", "匹配 Autodesk\\WI 安装临时目录。", "使用缓存清理入口处理。");
        if (AtOrUnder(System.IO.Path.Combine(local, "Google", "GoogleUpdater", "crx_cache")))
            return new("Google 更新包缓存", "可清理缓存", "Google 更新器下载的更新组件包缓存，清理后不影响 Chrome 等已有软件。", "匹配 GoogleUpdater\\crx_cache 缓存目录。", "使用一键清垃圾处理。");
        if (AtOrUnder(System.IO.Path.Combine(local, "electron", "Cache")))
            return new("Electron 内核下载缓存", "可清理缓存", "Electron 框架本地缓存的运行时压缩包，清理后仅在重新下载构建时再次拉取。", "匹配 electron\\Cache 缓存目录。", "使用一键清垃圾处理。");
        if ((Under(System.IO.Path.Combine(roaming, "openscreen")) || Under(System.IO.Path.Combine(roaming, "Recordly"))) && (Has("Cache") || Has("Code Cache") || Has("GPUCache")))
            return new("录屏软件界面内核缓存", "可清理缓存", "关闭对应录屏软件后可安全清理界面渲染缓存，不会删除录屏视频或工程。", "位于录屏软件浏览器内核缓存子目录。", "关闭软件后使用一键清垃圾处理。");
        if (AtOrUnder(System.IO.Path.Combine(roaming, "openscreen")))
            return new("Openscreen 录屏原始视频与工程数据", "按需清理或搬家", "包含未导出的录屏原始 MP4 视频、工程配置与本地语音模型，直接删会丢失原始录像。", "位于 Roaming\\openscreen 录屏数据目录。", "建议在「防占 C 盘」一键无感搬家到其他盘，或确认已导出后删除旧录像。");
        if (AtOrUnder(System.IO.Path.Combine(roaming, "Recordly")))
            return new("Recordly 录屏数据与工程", "按需清理或搬家", "包含 Recordly 录制的视频文件与项目数据，直接删除将无法恢复未导出的录像。", "位于 Roaming\\Recordly 录屏数据目录。", "建议无感搬家到其他盘，避免继续往 C 盘写录像。");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (AtOrUnder(System.IO.Path.Combine(userProfile, "AppData", "ACLOS")))
            return new("ACLOS 游戏高光录屏视频", "按需清理或搬家", "游戏辅助自动录制的高光回放 MP4 视频，删前请确认已无需留存精华片段。", "位于 AppData\\ACLOS 游戏高光录屏目录。", "不需要的历史片段可直接移入回收站，仍需保留可搬家到其他盘。");
        if (Has("WeChat Files") || (Has("Tencent") && Has("WeChat")))
            return new("微信聊天记录、图片与接收文件", "建议通过微信迁移或清理", "直接删除会永久丢失本地聊天记录、历史图片和接收文件。", "路径匹配微信数据目录结构。", "优先在微信「设置 → 文件管理」更改文件存储目录到其他盘，或使用微信自带存储空间清理。");
        if (Has(".espressif") || Has(".platformio"))
            return new("嵌入式开发环境与工具链（ESP-IDF / PlatformIO）", "按需清理或外迁", "删除后需重新下载工具链和 SDK，可能耗时较长。", "路径匹配 .espressif 或 .platformio 开发环境目录。", "仍需开发可迁至其他盘并建目录联接，不再开发时可整体移除。");
        if (Has("ms-playwright") || Has(".chromium-browser-snapshots"))
            return new("浏览器自动化测试内核（Playwright / Chromium）", "按需删除", "删除后再次运行浏览器自动化脚本需重新下载内核。", "路径匹配 ms-playwright 或 .chromium-browser-snapshots 目录。", "确认暂无自动化脚本依赖后可清理，需要时可重新下载。");
        if (Has("codex-runtimes"))
            return new("AI 编程工具运行时缓存（Codex Runtimes）", "按需删除", "删除后对应工具下次启动或执行任务时可能需要重新拉取运行时。", "路径匹配 codex-runtimes 缓存目录。", "确认无需离线保留后可清理或迁移至其他盘。");
        if (Under(System.IO.Path.Combine(local, "JetBrains")) && (Has("caches") || Has("index") || Has("jcef_cache")))
            return new("JetBrains IDE 索引与界面缓存", "关闭 IDE 后可清理", "清理后下次打开项目会重建代码索引，首次加载稍慢，不丢失代码和设置。", "路径位于 LocalAppData\\JetBrains 缓存子目录。", "关闭对应 JetBrains IDE 后再清理。");
        if (AtOrUnder(System.IO.Path.Combine(roaming, "Tencent")))
            return new("腾讯系软件用户数据与缓存（WeGame/腾讯视频/QQ 等）", "需确认用途", "可能同时包含应用缓存、离线视频、游戏数据和聊天配置。", "位于 Roaming\\Tencent 应用数据目录。", "展开子目录确认具体软件，优先使用对应软件内置清理功能。");
        if (AtOrUnder(System.IO.Path.Combine(roaming, "kingsoft")))
            return new("WPS / 金山办公应用数据与缓存", "需确认用途", "可能包含 WPS 缓存、模板以及云文档本地副本。", "位于 Roaming\\kingsoft 应用数据目录。", "展开子目录查看缓存与云文档本地副本，优先通过 WPS 内置工具清理。");
        if (Has("Docker") || Has("wsl") || extension is ".vhd" or ".vhdx")
            return new("虚拟磁盘、容器或 Linux 子系统数据", "建议保留", "直接删除可能丢失整个虚拟系统、容器或其中的文件。", "根据虚拟磁盘扩展名或平台目录识别。", "通过 Docker、WSL 或虚拟机管理工具检查。");
        var app = applications?.Where(a => !string.IsNullOrWhiteSpace(a.Location) && AtOrUnder(a.Location)).OrderByDescending(a => a.Location.Length).FirstOrDefault();
        if (app != null) return new($"{app.Name} 的安装内容", "建议卸载软件", "手动删除可能使软件损坏，并留下服务或注册表配置。", "与已安装软件登记的安装位置匹配。", "在软件卸载页面选择 " + app.Name + "。");
        if (Has("Program Files") || Has("Program Files (x86)")) return new("软件安装目录或共享组件", "建议保留", "删除可能使软件或依赖它的其他应用失效。", "路径包含标准软件安装目录段。", "通过软件卸载入口处理。");
        if (directory && contents != null)
        {
            bool Contains(string name) => contents.Contains(name, StringComparer.OrdinalIgnoreCase);
            if (Contains("main.py") && Contains("nodes.py")) return new("疑似 ComfyUI 图像生成工具目录", "不用该工具时再处理", "删除整个目录可能同时删除模型、插件、工作流及生成图片。", "扫描到 main.py 和 nodes.py 组合。", "展开查看 models、custom_nodes、input、output 等目录，分别判断。");
            if (Contains("webui.py") && Contains("launch.py")) return new("疑似 Stable Diffusion WebUI 目录", "不用该工具时再处理", "可能包含模型、扩展和生成图片。", "扫描到 webui.py 和 launch.py 组合。", "展开 models、extensions 和 outputs 分别确认。");
            if (directoryNames?.Contains("conda-meta", StringComparer.OrdinalIgnoreCase) == true) return new("Conda Python 环境", "不再使用环境时可移除", "使用这个环境的项目或 AI 工具会失去依赖。", "扫描发现 conda-meta 子目录。", "确认环境用途后，通过 Conda 管理该环境。");
            if (Contains("pyvenv.cfg")) return new("Python 虚拟环境", "建议保留", "删除后对应项目或 AI 工具可能无法运行。", "扫描中发现 pyvenv.cfg 环境配置。", "通过所属项目管理环境。");
            if (Contains("package.json")) return new("JavaScript / Node.js 项目", "建议保留", "可能包含项目源码、配置和未保存到版本库的修改。", "扫描中发现 package.json 项目清单。", "确认项目与备份后决定。");
            if (Contains("pyproject.toml") || Contains("requirements.txt")) return new("Python 项目或 AI 工具目录", "建议保留", "可能包含代码、依赖说明及工具数据。", "扫描中发现 Python 项目或依赖清单。", "确认工具用途及备份后决定。");
            if (contents.Any(name => name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))) return new("C# / .NET 项目", "建议保留", "可能包含源码、项目配置与构建产物。", "扫描中发现 .csproj 项目文件。", "确认源码备份后决定，构建缓存需单独判断。");
        }
        if (extension is ".msi" or ".msix" or ".appx") return new("软件安装包", "确认后可删除", "如果已完成安装且无需离线重装，可删除此安装包。", "根据安装包扩展名识别。", "确认已有可用安装来源和备份。");
        if (extension == ".exe") return new("可执行程序，也可能是安装包", "需确认用途", "可能是便携软件、游戏或安装包，单凭扩展名无法确认。", "扩展名为 .exe。", "查看所在文件夹和发布者，已安装软件通过卸载处理。");
        if (extension is ".zip" or ".7z" or ".rar" or ".iso" or ".tar" or ".gz") return new("压缩包、备份或磁盘镜像", "需确认内容", "其中可能有唯一副本、备份或离线安装资料。", "根据压缩包或镜像扩展名识别。", "确认内容已有其他副本后再决定。");
        if (extension is ".jpg" or ".jpeg" or ".png" or ".heic" or ".mp4" or ".mkv" or ".mov" or ".mp3" or ".flac" or ".wav" or ".pdf" or ".docx" or ".xlsx" or ".pptx")
            return new("照片、视频、音频或个人文档", "由你决定保留", "删除可能丢失个人资料，应先确认内容和备份。", "根据媒体或文档扩展名识别。", "打开文件或所在文件夹确认。");
        if (Has("AppData") || Has("ProgramData")) return new("应用配置、缓存或用户数据", "需确认用途", "此目录可能同时包含登录信息、配置、存档和缓存。", "位于应用数据目录，尚无更具体的识别规则。", "查看所属软件，优先使用软件自己的清理功能。");
        if (extension is ".log" or ".dmp") return new("日志或故障诊断数据", "确认后可删除", "可能失去故障排查记录，正在使用的文件应保留。", "根据日志或转储文件扩展名识别。", "确认无需排查历史问题，关闭所属应用后再处理。");
        if (extension is ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".cs" or ".cpp" or ".rs" or ".ipynb") return new("程序源码或开发笔记", "建议保留", "可能丢失项目源码、修改或实验结果。", "根据常见代码扩展名识别。", "先确认版本控制或其他备份。");
        if (extension is ".dll" or ".pyd" or ".so") return new("程序库或扩展组件", "建议保留", "删除可能导致应用无法启动或部分功能失效。", "根据程序库扩展名识别。", "通过所属软件或开发环境管理。");
        if (extension is ".db" or ".sqlite" or ".sqlite3") return new("数据库或应用存储", "需确认用途", "可能保存聊天记录、项目、业务数据或应用配置。", "根据数据库扩展名识别。", "确认所属软件与备份，关闭应用后处理。");
        if (Has("cache") || Has(".cache") || Has("temp") || Has("tmp")) return new("疑似缓存或临时目录中的内容", "需确认用途", "目录名只能作为线索，其中可能包含模型、未保存资料或应用必需数据。", "仅目录名匹配缓存或临时位置，缺少明确归属证据。", "查看具体文件用途和所属应用后决定。");
        return new(directory ? "普通文件夹，内部用途需继续查看" : "尚未识别的文件", "暂时保留", "现有信息不足，无法证明删除后的影响。", "没有匹配到可靠的用途规则。", directory ? "双击展开，查看内部的大文件和用途。" : "查看所在目录和关联软件后决定。");
    }
}
