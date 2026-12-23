using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlhPro.Core;

public static class PresetPolicy
{
    // 校验每一条记录，避免混入其他页面的参数后被反序列化成一份全默认预设。
    public static List<T> ReadEntries<T>(string json, bool image) where T : class
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("预设须为列表");
        var result = new List<T>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("Params", out var p) || p.ValueKind != JsonValueKind.Object)
                throw new JsonException("缺少预设参数");
            bool isImage = p.TryGetProperty("W2xModel", out _) || p.TryGetProperty("PreDenoise", out _)
                || p.TryGetProperty("W2xModelName", out _);
            bool isVideo = p.TryGetProperty("Up", out _) || p.TryGetProperty("Interp", out _)
                || p.TryGetProperty("DedupOn", out _);
            if (isImage == isVideo || image != isImage) throw new JsonException("预设类型不匹配");
            result.Add(item.Deserialize<T>() ?? throw new JsonException("预设为空"));
        }
        return result;
    }

    // Reserve official names even if their rows were removed locally.
    public static string UniqueName(string? requested, IEnumerable<string> names)
    {
        string stem = string.IsNullOrWhiteSpace(requested) ? "预设" : requested.Trim();
        var taken = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        string name = stem;
        for (int i = 2; taken.Contains(name); ++i) name = $"{stem} ({i})";
        return name;
    }

    // Untagged 0..3 were also written by the four-choice UI. Never shift
    // those without evidence of the older layout.
    public static int ImageScale(int index, int optionCount)
        => Math.Clamp(optionCount == 5 ? index - 1 : index, 0, 3);

    public static string Serialize<T>(IEnumerable<T> presets)
    {
        var array = JsonSerializer.SerializeToNode(presets)!.AsArray();
        foreach (var entry in array)
        {
            if (entry?["Params"] is not JsonObject settings) continue;
            settings.Remove("OutDir");
            settings.Remove("Gpu");
            settings.Remove("Remember");
            // 预设只携带处理参数，选择范围属于当前列表。
            settings.Remove("SelectedOnly");
        }
        return array.ToJsonString();
    }
}
