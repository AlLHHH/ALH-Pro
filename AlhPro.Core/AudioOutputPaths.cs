namespace AlhPro.Core;

/// <summary>按用户导入的原文件生成成品路径。提取、分轨用的临时 WAV 不参与命名。</summary>
public sealed class AudioOutputPaths
{
    private readonly string _directory;
    private readonly string _name;
    private readonly string _extension;

    public AudioOutputPaths(string sourcePath, string? outputDirectory, string extension)
    {
        _directory = outputDirectory ?? Path.GetDirectoryName(Path.GetFullPath(sourcePath))
            ?? throw new ArgumentException("无法确定源文件目录，请选择输出文件夹。");
        _name = Path.GetFileNameWithoutExtension(sourcePath);
        _extension = extension;
    }

    /// <summary>每批只检查一次用户指定的目录。留空时由每个文件分别决定目录。</summary>
    public static string? PrepareDirectory(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var path = input.Trim();
        // 资源管理器的“复制文件地址”会带一对双引号。
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"')
            path = path[1..^1];
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("请输入完整的文件夹路径，或用“浏览”选择文件夹。");
        path = Path.GetFullPath(path);
        if (File.Exists(path)) throw new IOException("所填路径指向文件，请选择文件夹。");
        Directory.CreateDirectory(path);
        // 已存在的只读目录也能通过 CreateDirectory，提前检查，避免长时间分离后才发现无法写入。
        using var probe = new FileStream(Path.Combine(path, Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        return path;
    }

    public string ForEffect(string effect)
    {
        var stem = Path.Combine(_directory, $"{_name}_{effect}");
        return NextAvailable(stem);
    }

    public (string Vocals, string Accompaniment) ForSeparation()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_directory, _name + "_分离")).FullName;
        return (NextAvailable(Path.Combine(folder, "人声")), NextAvailable(Path.Combine(folder, "伴奏")));
    }

    private string NextAvailable(string stem)
    {
        string path = stem + _extension;
        for (int i = 2; Path.Exists(path); i++)
            path = $"{stem} ({i}){_extension}";
        return path;
    }
}
