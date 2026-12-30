using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using AlhPro.Core;

namespace ALHPro;

/// <summary>【跨厂商显存读数 · 2026-09-24】用 Windows 性能计数器「GPU Adapter Memory」读"当前已用显存",
/// 让 AMD/Intel 机器也能真测空闲显存(此前只有 NVIDIA 能读 nvidia-smi ⇒ 显存墙在 A 卡/核显上整层失效)。
///
/// 【为什么走 PDH 而不是厂商 SDK】ADL(AMD)/厂商私有接口都要额外依赖与各自硬件才能验证;性能计数器是
/// Windows 自带、1709 起就有、**跨厂商**。读数换算与 LUID 解析都在
/// <see cref="AlhPro.Core.GpuMemCounters"/>(纯逻辑 + 单测),这里只负责 P/Invoke 与控制台语系无关的
/// 计数器名(用 <c>PdhAddEnglishCounter</c>,中文系统上也能工作)。
///
/// 【失败即返回 null】任何一步失败(计数器集不存在、权限、驱动不给数)都返回 null ⇒ 上层保持"未实测",
/// **绝不返回估值冒充实测**(这条是 1.3.x 的教训:曾经用"总量×0.8"当实测值,把好机器误降档)。
///
/// 【已知边界】① 多实例(多卡)且拿不到目标 LUID 时,<see cref="AlhPro.Core.GpuMemCounters.SumDedicatedBytes"/>
/// 会把各适配器已用求和 ⇒ 多卡机偏保守(低估空闲、少放批次),不会反向放行;
/// ② 计数器的"已用"与 DXGI 的 DedicatedVideoMemory 口径不完全一致,换算后由
/// <see cref="AlhPro.Core.GpuMemCounters.FreeVramGB"/> 钳到 [0, 总量]。 </summary>
internal static class GpuMemoryPdh
{
    private const uint PDH_MORE_DATA = 0x800007D2;
    private const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
    private const uint PDH_CSTATUS_NEW_DATA = 0x00000001;
    private const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE { public uint CStatus; public double doubleValue; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufSize,
        out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    /// <summary>读数:各适配器实例的 (实例名, 已用字节)。失败返回 null(调用方保持"未实测")。</summary>
    internal static List<(string Name, double Bytes)>? TryReadDedicatedUsage()
    {
        IntPtr query = IntPtr.Zero, counter = IntPtr.Zero;
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) return null;
            // 英文计数器路径:系统语言为中文时 PdhAddCounterW 会失败,必须用 AddEnglishCounter
            if (PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out counter) != 0)
                return null;
            if (PdhCollectQueryData(query) != 0) return null;
            // 第一次采集后"已用"就是即时值(不是速率),不需要第二遍

            uint size = 0, count = 0;
            uint rc = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref size, out count, IntPtr.Zero);
            if (rc != PDH_MORE_DATA || size == 0) return null;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                rc = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE, ref size, out count, buf);
                if (rc != 0) return null;
                var list = new List<(string, double)>((int)count);
                int stride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buf + i * stride);
                    string name = item.szName == IntPtr.Zero ? "" : (Marshal.PtrToStringUni(item.szName) ?? "");
                    if (item.FmtValue.CStatus is not (PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA)) continue;
                    list.Add((name, item.FmtValue.doubleValue));
                }
                return list;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return null; }
        finally
        {
            if (counter != IntPtr.Zero) { /* 由 query 释放 */ }
            if (query != IntPtr.Zero) PdhCloseQuery(query);
        }
    }

    internal readonly record struct DxgiAdapterLuidInfo(
        int Index, string Name, long DedicatedBytes, bool Software, uint LuidHigh, uint LuidLow);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128, ArraySubType = UnmanagedType.U2)]
        public char[] Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public long DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiEnumAdapters1Fn(IntPtr self, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiGetDesc1Fn(IntPtr self, out DXGI_ADAPTER_DESC1 desc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint DxgiReleaseFn(IntPtr self);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    private const int SlotRelease = 2;
    private const int SlotGetDesc1 = 10;
    private const int SlotEnumAdapters1 = 12;
    private const uint DxgiAdapterFlagSoftware = 2;

    private static IntPtr VtblSlot(IntPtr comObj, int slot)
    {
        var vtbl = Marshal.ReadIntPtr(comObj);
        return Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
    }

    /// <summary>轻量 vtable 枚举 DXGI 适配器（读取 AdapterLuid 与 DedicatedVideoMemory，不依赖 built-in COM 或 EngineService）。</summary>
    internal static List<DxgiAdapterLuidInfo> EnumerateDxgiAdapterLuids()
    {
        var list = new List<DxgiAdapterLuidInfo>();
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            var riid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref riid, out factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
                return list;
            try
            {
                var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<DxgiEnumAdapters1Fn>(VtblSlot(factoryPtr, SlotEnumAdapters1));
                for (uint i = 0; ; i++)
                {
                    if (enumAdapters1(factoryPtr, i, out var adapterPtr) != 0 || adapterPtr == IntPtr.Zero) break;
                    try
                    {
                        var getDesc1 = Marshal.GetDelegateForFunctionPointer<DxgiGetDesc1Fn>(VtblSlot(adapterPtr, SlotGetDesc1));
                        if (getDesc1(adapterPtr, out var desc) == 0)
                        {
                            string name = desc.Description != null ? new string(desc.Description).TrimEnd('\0', ' ') : "";
                            if (name.Length > 0)
                            {
                                list.Add(new DxgiAdapterLuidInfo(
                                    (int)i, name, desc.DedicatedVideoMemory,
                                    (desc.Flags & DxgiAdapterFlagSoftware) != 0,
                                    unchecked((uint)desc.LuidHigh), desc.LuidLow));
                            }
                        }
                    }
                    finally
                    {
                        try { Marshal.GetDelegateForFunctionPointer<DxgiReleaseFn>(VtblSlot(adapterPtr, SlotRelease))(adapterPtr); } catch { }
                    }
                }
            }
            finally
            {
                try { Marshal.GetDelegateForFunctionPointer<DxgiReleaseFn>(VtblSlot(factoryPtr, SlotRelease))(factoryPtr); } catch { }
            }
        }
        catch { }
        return list;
    }

    private static bool HasMatchingLuid(List<(string Name, double Bytes)> instances, (uint High, uint Low) target)
    {
        foreach (var (name, _) in instances)
        {
            var luid = GpuMemCounters.ParseInstanceLuid(name);
            if (luid.HasValue && luid.Value.High == target.High && luid.Value.Low == target.Low)
                return true;
        }
        return false;
    }

    /// <summary>空闲显存(GB):用 PDH 的"已用"与给定总量换算；指定 luidFilter 时仅在存在该 LUID 实例时返回实测值（含 0.0 GB）。</summary>
    internal static double? TryGetFreeVramGB(double totalVramGB, (uint High, uint Low)? luidFilter = null)
    {
        var instances = TryReadDedicatedUsage();
        if (instances == null || instances.Count == 0) return null;
        if (luidFilter.HasValue && !HasMatchingLuid(instances, luidFilter.Value)) return null;
        double used = GpuMemCounters.SumDedicatedBytes(instances.Select(x => (x.Name, x.Bytes)), luidFilter);
        return GpuMemCounters.FreeVramGB(totalVramGB, used);
    }

    /// <summary>按目标显卡名通过 DXGI LUID 匹配对应 PDH 计数器实例，允许返回 0.0 GB 作为合法实测值。</summary>
    internal static (bool Found, double TotalGb, double? FreeGb, bool ExactMatch) TryGetVramForGpu(
        string? targetGpuName, double? fallbackTotalGb = null)
    {
        string cleaned = GpuSelectionRules.CleanDeviceName(targetGpuName) ?? "";
        if (cleaned.Length == 0 || GpuName.IsD3D12Translation(cleaned))
            return (false, 0, null, false);

        var hardware = EnumerateDxgiAdapterLuids().Where(a => !a.Software).ToList();
        var matches = hardware.Where(a => GpuSelectionRules.NameMatches(a.Name, cleaned)).ToList();
        if (matches.Count == 0) return (false, 0, null, false);

        var instances = TryReadDedicatedUsage();
        bool hasPdh = instances != null && instances.Count > 0;

        if (matches.Count == 1)
        {
            var m = matches[0];
            double totalGb = m.DedicatedBytes > 1073741824L
                ? m.DedicatedBytes / 1073741824.0
                : (fallbackTotalGb is > 0 ? fallbackTotalGb.Value : 0);
            if (totalGb <= 0) return (true, 0, null, true);

            double? freeGb = null;
            var luid = (m.LuidHigh, m.LuidLow);
            if (hasPdh && HasMatchingLuid(instances!, luid))
            {
                double used = GpuMemCounters.SumDedicatedBytes(instances!.Select(x => (x.Name, x.Bytes)), luid);
                freeGb = GpuMemCounters.FreeVramGB(totalGb, used);
            }
            return (true, totalGb, freeGb, true);
        }

        // 多张同型号硬件适配器：无法仅凭名字唯一确定绑定哪一张，保守取最低总量与最低空闲（须全部命中 PDH LUID 才标记已实测空闲）
        double minTotal = double.MaxValue;
        double? minFree = null;
        bool allHaveTotal = true;
        bool allHaveFree = hasPdh;
        foreach (var m in matches)
        {
            double totalGb = m.DedicatedBytes > 1073741824L
                ? m.DedicatedBytes / 1073741824.0
                : (fallbackTotalGb is > 0 ? fallbackTotalGb.Value : 0);
            if (totalGb <= 0) { allHaveTotal = false; allHaveFree = false; continue; }
            if (totalGb < minTotal) minTotal = totalGb;

            if (allHaveFree)
            {
                var luid = (m.LuidHigh, m.LuidLow);
                if (!HasMatchingLuid(instances!, luid)) { allHaveFree = false; continue; }
                double used = GpuMemCounters.SumDedicatedBytes(instances!.Select(x => (x.Name, x.Bytes)), luid);
                double? f = GpuMemCounters.FreeVramGB(totalGb, used);
                if (!f.HasValue) { allHaveFree = false; continue; }
                minFree = minFree.HasValue ? Math.Min(minFree.Value, f.Value) : f.Value;
            }
        }
        return (true, allHaveTotal && minTotal < double.MaxValue ? minTotal : 0, allHaveFree ? minFree : null, false);
    }
}
