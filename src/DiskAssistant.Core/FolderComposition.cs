namespace DiskAssistant.Core;

public sealed class FolderComposition
{
    private readonly long[] sizes = new long[8];
    private static readonly string[] Labels = ["AI 模型", "视频与音频", "图片", "压缩包与镜像", "程序与组件", "文档与数据库", "源码", "其他内容"];

    internal void AddFile(string path, long bytes)
    {
        var index = System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".gguf" or ".safetensors" or ".ckpt" or ".onnx" or ".pt" or ".pth" => 0,
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".mp3" or ".wav" or ".flac" => 1,
            ".jpg" or ".jpeg" or ".png" or ".heic" or ".webp" => 2,
            ".zip" or ".7z" or ".rar" or ".iso" or ".tar" or ".gz" => 3,
            ".exe" or ".dll" or ".pyd" or ".msi" or ".msix" => 4,
            ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".db" or ".sqlite" or ".sqlite3" => 5,
            ".py" or ".cs" or ".js" or ".ts" or ".cpp" or ".rs" or ".ipynb" => 6,
            _ => 7
        };
        sizes[index] += bytes;
    }
    internal void Add(FolderComposition other)
    {
        for (var index = 0; index < sizes.Length; index++) sizes[index] += other.sizes[index];
    }
    public string Summary => string.Join("，", sizes.Select((bytes, index) => (Bytes: bytes, Index: index)).Where(v => v.Bytes > 0).OrderByDescending(v => v.Bytes).Take(3)
        .Select(v => $"{Labels[v.Index]} {Format.Bytes(v.Bytes)}（{v.Bytes * 100d / sizes.Sum():F0}%）"));

    public FileAssessment Describe(long fileCount)
    {
        var total = sizes.Sum();
        var largest = Array.IndexOf(sizes, sizes.Max());
        var evidence = $"根据扫描到的 {fileCount:N0} 个文件及扩展名统计。{Summary}。";
        if (total <= 0) return new("空文件夹或内容尚未读取", "需确认内容", "需要确认是否仍由应用使用。", evidence, "查看具体内容与所属软件。");
        bool dominant = largest != 7 && sizes[largest] >= total * 0.6;
        if (!dominant) return new("内容用途尚需确认的文件夹", "需逐项确认", "其中可能包含程序、个人数据或缓存。", evidence, "优先展开体积最大的子目录，分别判断。");
        var purpose = $"以{Labels[largest]}为主的文件夹";
        return largest switch
        {
            0 => new(purpose, "不再使用模型时可删除对应文件", "删除模型后，对应模型将无法使用，再次使用需要重新下载。文件夹内其他内容需另外确认。", evidence, "展开查看具体模型，确认不用的模型文件后处理。"),
            1 or 2 => new(purpose, "确认不需要的内容后可删除", "可能丢失视频、音频或照片，这些内容是否需要由你决定。", evidence, "先查看文件内容，选择不再需要的项目。"),
            3 => new(purpose, "确认内容后可删除对应文件", "可能包含安装介质、备份或唯一资料。", evidence, "确认压缩包或镜像里的内容已经不再需要。"),
            4 => new(purpose, "先确认所属软件", "直接删除可能使软件无法使用，其中也可能包含安装包。", evidence, "展开查看具体程序；已安装软件通过软件卸载入口处理。"),
            5 => new(purpose, "由你决定保留", "可能丢失个人文档或应用中的记录。", evidence, "查看具体文档或所属应用。"),
            _ => new(purpose, "建议保留项目源码", "可能丢失项目代码或实验内容。", evidence, "确认项目是否仍需要，再决定具体文件。")
        };
    }
}
