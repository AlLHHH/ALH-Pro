using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AlhPro.Core;

/// <summary>
/// 广告列表本地缓存的读写与内容指纹(Core 纯存储逻辑,根目录可注入 ⇒ 行为测试用独立临时缓存,
/// 不触碰用户 %LOCALAPPDATA%\ALHPro\ads)。格式/判据仍来自 <see cref="AdCache"/>:
///   · 先写 .tmp 再改名,避免半截 JSON;
///   · 完整轮落盘时收掉超出本次张数的旧 adN.json(正常下架),不动认不出编号的文件;
///   · saved.txt 记录保存时刻;指纹按卡片内容顺序序列化,不依赖 UI。
/// </summary>
public static class AdFeedCache
{
    public static bool TryLoad(string? localAppDataRoot, out AdInfo[] ads, out DateTime savedUtc)
    {
        ads = Array.Empty<AdInfo>();
        savedUtc = DateTime.MinValue;
        try
        {
            var dir = AdCache.Dir(localAppDataRoot);
            if (!Directory.Exists(dir)) return false;
            var list = new List<AdInfo>();
            for (int i = 1; i <= AdCache.MaxFiles; i++)
            {
                var f = Path.Combine(dir, AdCache.FileNameOf(i));
                if (!File.Exists(f)) break;
                var ad = AdCache.ParseAd(File.ReadAllText(f));
                if (ad is null) continue;
                list.Add(ad);
            }
            if (list.Count == 0) return false;
            ads = list.ToArray();
            try
            {
                var stamp = Path.Combine(dir, AdCache.StampFileName);
                if (File.Exists(stamp)
                    && DateTime.TryParse(File.ReadAllText(stamp).Trim(), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var t))
                    savedUtc = t.ToUniversalTime();
            }
            catch { }
            return true;
        }
        catch
        {
            ads = Array.Empty<AdInfo>();
            savedUtc = DateTime.MinValue;
            return false;
        }
    }

    public static bool TrySave(string? localAppDataRoot, AdInfo[] ads, out DateTime savedUtc)
    {
        savedUtc = DateTime.MinValue;
        try
        {
            var dir = AdCache.Dir(localAppDataRoot);
            Directory.CreateDirectory(dir);
            for (int i = 0; i < ads.Length; i++)
            {
                var f = Path.Combine(dir, AdCache.FileNameOf(i + 1));
                var tmp = f + ".tmp";
                File.WriteAllText(tmp, AdCache.ToJson(ads[i]), new UTF8Encoding(false));
                File.Move(tmp, f, overwrite: true);
            }
            // 作者删了广告 → 把多出来的旧缓存文件收掉(编号在本次张数之外的;认不出编号的不动)
            foreach (var f in Directory.EnumerateFiles(dir, "ad*.json"))
            {
                var idx = AdCache.IndexOf(Path.GetFileName(f));
                if (idx <= 0 || idx > ads.Length) { try { File.Delete(f); } catch { } }
            }
            savedUtc = DateTime.UtcNow;
            File.WriteAllText(Path.Combine(dir, AdCache.StampFileName), savedUtc.ToString("o"));
            return true;
        }
        catch
        {
            savedUtc = DateTime.MinValue;
            return false;
        }
    }

    public static string Fingerprint(AdInfo[] ads)
    {
        var lines = new List<string>(ads?.Length ?? 0);
        if (ads is not null)
            foreach (var a in ads)
                lines.Add($"{a.Title}|{a.Text}|{a.Image}|{a.Link}|{a.LinkText}|{a.Sponsor}");
        return AdMirror.Fingerprint(lines);
    }
}
