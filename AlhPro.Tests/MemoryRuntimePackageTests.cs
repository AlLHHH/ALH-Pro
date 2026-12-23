using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Xunit;

namespace AlhPro.Tests;

public class MemoryRuntimePackageTests
{
    static readonly string Root = FindRoot();

    static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ImgUpscalerUI", "ImgUpscalerUI.csproj")))
                return dir.FullName;
        throw new DirectoryNotFoundException("找不到 ImgUpscalerUI");
    }

    [Theory]
    [InlineData("vcomp140.dll", @"..\assets\runtime\vcomp140.dll")]
    [InlineData("ncnn.dll", @"MemoryVideo\ncnn.dll")]
    public void AppLocalX64RuntimeIsInBuildAndPublishRoot(string name, string source)
    {
        string app = Path.Combine(Root, "ImgUpscalerUI");
        var project = XDocument.Load(Path.Combine(app, "ImgUpscalerUI.csproj"));
        var item = Assert.Single(project.Descendants("None").Where(e => (string?)e.Attribute("Link") == name));
        Assert.Equal(source, (string?)(item.Attribute("Include") ?? item.Attribute("Update")));
        Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToOutputDirectory"));
        Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToPublishDirectory"));

        using var input = File.OpenRead(Path.Combine(app, source.Replace('\\', Path.DirectorySeparatorChar)));
        using var pe = new PEReader(input);
        Assert.Equal(Machine.Amd64, pe.PEHeaders.CoffHeader.Machine);
        Assert.True(pe.PEHeaders.IsDll);
        Assert.True(pe.PEHeaders.PEHeader!.ExportTableDirectory.Size > 0);
    }

    [Fact]
    public void NcnnImportsHaveAppLocalVisualCppRuntimes()
    {
        // 直接检查交付的 DLL，避免测试机已安装 VC++ 运行库掩盖漏包。
        string app = Path.Combine(Root, "ImgUpscalerUI");
        using var input = File.OpenRead(Path.Combine(app, "MemoryVideo", "ncnn.dll"));
        using var pe = new PEReader(input);
        var table = pe.PEHeaders.PEHeader!.ImportTableDirectory;
        var imports = pe.GetSectionData(table.RelativeVirtualAddress).GetReader(0, table.Size);
        var runtimeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int descriptorSize = 20;
        while (imports.RemainingBytes >= descriptorSize)
        {
            // IMAGE_IMPORT_DESCRIPTOR 的第 4 个 DWORD 指向以零结尾的 DLL 名称。
            imports.Offset += 12;
            int nameRva = imports.ReadInt32();
            imports.Offset += 4;
            if (nameRva == 0) break;
            var reader = pe.GetSectionData(nameRva).GetReader();
            int length = reader.IndexOf(0);
            Assert.InRange(length, 1, 255);
            string name = reader.ReadUTF8(length).ToLowerInvariant();
            if (name.StartsWith("vcomp") || name.StartsWith("vcruntime") || name.StartsWith("msvcp"))
                runtimeNames.Add(name);
        }
        Assert.Contains("vcomp140.dll", runtimeNames);
        var project = XDocument.Load(Path.Combine(app, "ImgUpscalerUI.csproj"));
        foreach (string name in runtimeNames)
        {
            var item = Assert.Single(project.Descendants("None").Where(e => (string?)e.Attribute("Link") == name));
            string source = ((string)item.Attribute("Include")!).Replace('\\', Path.DirectorySeparatorChar);
            Assert.True(File.Exists(Path.Combine(app, source)), name);
            Assert.Equal("PreserveNewest", (string?)item.Attribute("CopyToOutputDirectory"));
            Assert.NotEqual("Never", (string?)item.Attribute("CopyToPublishDirectory"));
        }
    }
}
