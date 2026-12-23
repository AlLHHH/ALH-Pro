using System.Text.Json;

namespace AlhPro.Core;

public static class LocalJson
{
    // 主文件不存在时遵循首次启动/主动清除的语义，不复活旧备份。
    public static T Read<T>(string path, Action<string> onInvalid) where T : class
    {
        static T Parse(string file) => JsonSerializer.Deserialize<T>(File.ReadAllText(file))
            ?? throw new JsonException("设置内容为空");

        try { return Parse(path); }
        catch (JsonException ex)
        {
            onInvalid(ex.Message);
            if (!File.Exists(path + ".bak")) throw;
            return Parse(path + ".bak");
        }
    }
}
