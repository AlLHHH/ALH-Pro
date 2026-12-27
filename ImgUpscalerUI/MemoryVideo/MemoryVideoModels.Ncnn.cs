using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ALHPro;

internal sealed class NcnnLibrary
{
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint NetCreateFn();

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void NetDestroyFn(nint net);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint NetGetOptionFn(nint net);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void NetSetOptionFn(nint net, nint opt);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int NetLoadParamMemoryFn(nint net, nint param);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nuint NetLoadModelMemoryFn(nint net, nint model);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void NetClearFn(nint net);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int NetGetInputCountFn(nint net);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint NetGetInputNameFn(nint net, int index);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int NetGetOutputCountFn(nint net);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint NetGetOutputNameFn(nint net, int index);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void NetRegisterCustomLayerFn(nint net, nint type, nint creator, nint destroyer, nint userdata);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetNumThreadsFn(nint opt, int threads);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetUseVulkanFn(nint opt, int enable);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetUseLocalPoolAllocatorFn(nint opt, int enable);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void MatFillFloatFn(nint mat, float value);

	// ncnn_net_set_vulkan_device 在官方 C API 里是 void（已对照 ncnn c_api.h），
	// 设备索引是否真实生效只能靠「GPU 计数 + 绑定后再推理」来验证。
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void NetSetVulkanDeviceFn(nint net, int deviceIndex);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int OptionGetUseVulkanFn(nint opt);

	// C API 没有 ncnn_get_gpu_count；ncnn 只把 get_gpu_count() 作为 C++ 符号导出。
	// 这里按 MSVC x64 修饰名做「有则用、无则忽略」的只读探测，绝不作为必需依赖。
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int NcnnGpuCountFn();

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint NcnnGetGpuInfoFn(int deviceIndex);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint GpuInfoDeviceNameFn(nint gpuInfo);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void DestroyGpuInstanceFn();

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetUseFp16PackedFn(nint opt, int enable);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetUseFp16StorageFn(nint opt, int enable);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetUseFp16ArithmeticFn(nint opt, int enable);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint AllocatorCreatePoolFn();

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetBlobAllocatorFn(nint opt, nint allocator);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void OptionSetWorkspaceAllocatorFn(nint opt, nint allocator);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint LayerCreateFn();

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void LayerDestroyFn(nint layer);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint MatCreate1D(int w, nint allocator);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint MatCreate3D(int w, int h, int c, nint allocator);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint MatCloneFn(nint mat, nint allocator);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void MatDestroyFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint MatGetDataFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint MatGetChannelDataFn(nint mat, int channel);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int MatGetWFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int MatGetHFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int MatGetCFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nuint MatGetCStepFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int MatGetElemPackFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nuint MatGetElemSizeFn(nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void MatConvertPackingFn(nint src, out nint dst, int elempack, nint opt);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint ExtractorCreateFn(nint net);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate void ExtractorDestroyFn(nint extractor);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int ExtractorInputFn(nint extractor, nint name, nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate int ExtractorExtractFn(nint extractor, nint name, out nint mat);

	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	internal delegate nint NcnnVersionFn();


	private static readonly object CacheLock = new object();

	private static readonly Dictionary<string, NcnnLibrary> Cache = new Dictionary<string, NcnnLibrary>(StringComparer.OrdinalIgnoreCase);


	internal readonly nint Handle;

	internal readonly string LibraryPath;

	internal readonly string Version;

	internal readonly NetCreateFn NetCreate;

	internal readonly NetDestroyFn NetDestroy;

	internal readonly NetGetOptionFn NetGetOption;

	internal readonly NetSetOptionFn NetSetOption;

	internal readonly NetLoadParamMemoryFn NetLoadParamMemory;

	internal readonly NetLoadModelMemoryFn NetLoadModelMemory;

	internal readonly NetClearFn? NetClear;

	internal readonly NetGetInputCountFn NetGetInputCount;

	internal readonly NetGetInputNameFn NetGetInputName;

	internal readonly NetGetOutputCountFn NetGetOutputCount;

	internal readonly NetGetOutputNameFn NetGetOutputName;

	internal readonly NetRegisterCustomLayerFn NetRegisterCustomLayer;

	internal readonly OptionSetNumThreadsFn OptionSetNumThreads;

	internal readonly OptionSetUseVulkanFn OptionSetUseVulkan;

	internal readonly OptionSetUseLocalPoolAllocatorFn? OptionSetUseLocalPoolAllocator;

	internal readonly MatFillFloatFn? MatFillFloat;

	// 以下 Vulkan 相关导出在官方 20240820 C API 里属于「可选」：缺失时 Vulkan 直接不可用，
	// 但 CPU 路径必须照常工作。由 Bind 在构造后补齐，避免把可插拔能力写进构造函数签名。
	internal NetSetVulkanDeviceFn? NetSetVulkanDevice;

	internal OptionGetUseVulkanFn? OptionGetUseVulkan;

	private NcnnGpuCountFn? _getGpuCount;

	private NcnnGetGpuInfoFn? _getGpuInfo;

	private GpuInfoDeviceNameFn? _gpuInfoDeviceName;

	private DestroyGpuInstanceFn? _destroyGpuInstance;

	private int _gpuCount = int.MinValue;

	private IReadOnlyList<AlhPro.Core.GpuDeviceEntry>? _vulkanDevices;

	// 设备探测也会初始化原生实例，必须和建网登记、手动销毁共用入口。
	internal static readonly object VulkanGate = new();
	private static volatile bool _stopping;

	internal readonly OptionSetUseFp16PackedFn? OptionSetUseFp16Packed;

	internal readonly OptionSetUseFp16StorageFn? OptionSetUseFp16Storage;

	internal readonly OptionSetUseFp16ArithmeticFn? OptionSetUseFp16Arithmetic;

	internal readonly AllocatorCreatePoolFn? AllocatorCreatePool;

	internal readonly OptionSetBlobAllocatorFn? OptionSetBlobAllocator;

	internal readonly OptionSetWorkspaceAllocatorFn? OptionSetWorkspaceAllocator;

	internal readonly nint SharedAllocator;

	internal readonly LayerCreateFn LayerCreate;

	internal readonly LayerDestroyFn LayerDestroy;

	internal readonly MatCreate1D CreateMat1D;

	internal readonly MatCreate3D CreateMat3D;

	internal readonly MatCloneFn MatClone;

	internal readonly MatDestroyFn MatDestroy;

	internal readonly MatGetDataFn MatGetData;

	internal readonly MatGetChannelDataFn MatGetChannelData;

	internal readonly MatGetWFn MatGetW;

	internal readonly MatGetHFn MatGetH;

	internal readonly MatGetCFn MatGetC;

	internal readonly MatGetCStepFn MatGetCStep;

	internal readonly MatGetElemPackFn MatGetElemPack;

	internal readonly MatGetElemSizeFn MatGetElemSize;

	internal readonly MatConvertPackingFn MatConvertPacking;

	internal readonly ExtractorCreateFn ExtractorCreate;

	internal readonly ExtractorDestroyFn ExtractorDestroy;

	internal readonly ExtractorInputFn ExtractorInput;

	internal readonly ExtractorExtractFn ExtractorExtract;

	private NcnnLibrary(nint handle, string path, string version, NetCreateFn netCreate, NetDestroyFn netDestroy, NetGetOptionFn netGetOption, NetSetOptionFn netSetOption, NetLoadParamMemoryFn netLoadParamMemory, NetLoadModelMemoryFn netLoadModelMemory, NetClearFn? netClear, NetGetInputCountFn netGetInputCount, NetGetInputNameFn netGetInputName, NetGetOutputCountFn netGetOutputCount, NetGetOutputNameFn netGetOutputName, NetRegisterCustomLayerFn netRegisterCustomLayer, OptionSetNumThreadsFn optionSetNumThreads, OptionSetUseVulkanFn optionSetUseVulkan, OptionSetUseLocalPoolAllocatorFn? optionSetUseLocalPoolAllocator, OptionSetUseFp16PackedFn? optionSetUseFp16Packed, OptionSetUseFp16StorageFn? optionSetUseFp16Storage, OptionSetUseFp16ArithmeticFn? optionSetUseFp16Arithmetic, AllocatorCreatePoolFn? allocatorCreatePool, OptionSetBlobAllocatorFn? optionSetBlobAllocator, OptionSetWorkspaceAllocatorFn? optionSetWorkspaceAllocator, LayerCreateFn layerCreate, LayerDestroyFn layerDestroy, MatCreate1D createMat1D, MatCreate3D createMat3D, MatDestroyFn matDestroy, MatGetDataFn matGetData, MatGetChannelDataFn matGetChannelData, MatGetWFn matGetW, MatGetHFn matGetH, MatGetCFn matGetC, MatGetCStepFn matGetCStep, MatGetElemPackFn matGetElemPack, MatGetElemSizeFn matGetElemSize, MatConvertPackingFn matConvertPacking, MatFillFloatFn? matFillFloat, ExtractorCreateFn extractorCreate, ExtractorDestroyFn extractorDestroy, ExtractorInputFn extractorInput, ExtractorExtractFn extractorExtract)
	{
		Handle = handle;
		LibraryPath = path;
		Version = version;
		NetCreate = netCreate;
		NetDestroy = netDestroy;
		NetGetOption = netGetOption;
		NetSetOption = netSetOption;
		NetLoadParamMemory = netLoadParamMemory;
		NetLoadModelMemory = netLoadModelMemory;
		NetClear = netClear;
		NetGetInputCount = netGetInputCount;
		NetGetInputName = netGetInputName;
		NetGetOutputCount = netGetOutputCount;
		NetGetOutputName = netGetOutputName;
		NetRegisterCustomLayer = netRegisterCustomLayer;
		OptionSetNumThreads = optionSetNumThreads;
		OptionSetUseVulkan = optionSetUseVulkan;
		OptionSetUseLocalPoolAllocator = optionSetUseLocalPoolAllocator;
		OptionSetUseFp16Packed = optionSetUseFp16Packed;
		OptionSetUseFp16Storage = optionSetUseFp16Storage;
		OptionSetUseFp16Arithmetic = optionSetUseFp16Arithmetic;
		AllocatorCreatePool = allocatorCreatePool;
		OptionSetBlobAllocator = optionSetBlobAllocator;
		OptionSetWorkspaceAllocator = optionSetWorkspaceAllocator;
		SharedAllocator = allocatorCreatePool?.Invoke() ?? IntPtr.Zero;
		LayerCreate = layerCreate;
		LayerDestroy = layerDestroy;
		CreateMat1D = createMat1D;
		CreateMat3D = createMat3D;
		MatClone = Marshal.GetDelegateForFunctionPointer<MatCloneFn>(NativeLibrary.GetExport(handle, "ncnn_mat_clone"));
		MatDestroy = matDestroy;
		MatGetData = matGetData;
		MatGetChannelData = matGetChannelData;
		MatGetW = matGetW;
		MatGetH = matGetH;
		MatGetC = matGetC;
		MatGetCStep = matGetCStep;
		MatGetElemPack = matGetElemPack;
		MatGetElemSize = matGetElemSize;
		MatConvertPacking = matConvertPacking;
		MatFillFloat = matFillFloat;
		ExtractorCreate = extractorCreate;
		ExtractorDestroy = extractorDestroy;
		ExtractorInput = extractorInput;
		ExtractorExtract = extractorExtract;
	}

	/// <summary>Vulkan 计算与设备选择两个 C 导出是否齐全（缺一即 Vulkan 不可用）。</summary>
	internal bool VulkanExportsPresent => OptionSetUseVulkan != null && NetSetVulkanDevice != null;

	/// <summary>
	/// 本机 Vulkan 设备数量：&gt;0 可用；0 明确没有可用设备；-1 表示运行库没有设备计数导出（无法提前判断）。
	/// 首次调用会真正初始化 Vulkan 实例（ncnn 内部缓存实例，重复调用不再初始化）。
	/// </summary>
	internal int GpuCount
	{
		get
		{
			lock (VulkanGate)
			{
				if (_stopping) throw new ObjectDisposedException(nameof(NcnnLibrary));
				if (_gpuCount != int.MinValue)
				{
					return _gpuCount;
				}
				_gpuCount = -1;
				if (_getGpuCount != null)
				{
					try
					{
						_gpuCount = _getGpuCount();
						// 只要真的问过设备数，ncnn 就已经建好 Vulkan 实例；退出时必须显式收尾，
						// 否则进程退出码会是 0xC0000005（实测）。
						EnsureVulkanTeardownRegistered();
					}
					catch
					{
						_gpuCount = -1;
					}
				}
				return _gpuCount;
			}
		}
	}

	/// <summary>
	/// 枚举 ncnn.dll 内部真实看到的 Vulkan GPU 列表（索引 + 设备名），用于在绑定前核对目标显卡，
	/// 防止外部引擎（如 2025 版 waifu2x）与 20240820 ncnn.dll 的设备编号错位。
	/// 缺失 C++ 导出或查询失败时返回空列表（调用方回退到按索引绑定）。
	/// </summary>
	internal IReadOnlyList<AlhPro.Core.GpuDeviceEntry> EnumerateVulkanDevices()
	{
		lock (VulkanGate)
		{
			if (_stopping) throw new ObjectDisposedException(nameof(NcnnLibrary));
			if (_vulkanDevices != null)
			{
				return _vulkanDevices;
			}
			int count = GpuCount;
			if (count <= 0 || _getGpuInfo == null || _gpuInfoDeviceName == null)
			{
				_vulkanDevices = Array.Empty<AlhPro.Core.GpuDeviceEntry>();
				return _vulkanDevices;
			}
			var list = new List<AlhPro.Core.GpuDeviceEntry>(count);
			try
			{
				for (int i = 0; i < count; i++)
				{
					string name = "";
					try
					{
						nint info = _getGpuInfo(i);
						if (info != IntPtr.Zero)
						{
							nint namePtr = _gpuInfoDeviceName(info);
							if (namePtr != IntPtr.Zero)
							{
								name = Marshal.PtrToStringUTF8(namePtr) ?? "";
							}
						}
					}
					catch
					{
					}
					list.Add(new AlhPro.Core.GpuDeviceEntry(i, name));
				}
			}
			catch
			{
			}
			_vulkanDevices = list;
			return _vulkanDevices;
		}
	}

	/// <summary>
	/// 本机能否启用 Vulkan。probeGpu=true 时会真正询问设备数（只在调用方确实要用 GPU 时才做，
	/// 避免纯 CPU 任务在能力探测阶段就初始化 Vulkan 实例）。
	/// </summary>
	internal bool IsVulkanAvailable(bool probeGpu)
	{
		if (!VulkanExportsPresent)
		{
			return false;
		}
		return !probeGpu || GpuCount != 0;
	}

	/// <summary>
	/// 进程退出前释放 ncnn 的 Vulkan 全局实例。ncnn 的 C API 没有这一步，实例会留到 DLL 卸载，
	/// 由驱动在不确定顺序下清理，实测会让进程在退出码上出现 0xC0000005；产品侧只在进程收尾时调用一次。
	/// </summary>
	internal bool TryDestroyIdleVulkanInstance()
	{
		lock (VulkanGate)
		{
			if (_stopping || ActiveVulkanNetCount != 0) return false;
			DestroyVulkanGpuInstance();
			return true;
		}
	}

	private void DestroyVulkanGpuInstance()
	{
		DestroyGpuInstanceFn? fn = _destroyGpuInstance;
		if (fn == null)
		{
			return;
		}
		try
		{
			fn();
			_gpuCount = int.MinValue;
			_vulkanDevices = null;
			VulkanOwners.Remove(Handle);
		}
		catch
		{
		}
	}

	private static readonly Dictionary<nint, NcnnLibrary> VulkanOwners = new();

	private static int _teardownRegistered;

	private static int _activeVulkanNets;

	private static int _teardownSkipped;

	/// <summary>当前仍然存活（尚未 NetDestroy）的 Vulkan ncnn 网络数量，供退出收尾与自检使用。</summary>
	internal static int ActiveVulkanNetCount => Volatile.Read(ref _activeVulkanNets);

	/// <summary>上一次进程退出收尾是否因为仍有活跃 Vulkan 网络而跳过销毁（true = 交给 OS 回收）。</summary>
	internal static bool LastTeardownSkipped => Volatile.Read(ref _teardownSkipped) != 0;

	/// <summary>ProcessExit 收尾钩子是否已经注册。</summary>
	internal static bool TeardownHookRegistered => Volatile.Read(ref _teardownRegistered) != 0;

	/// <summary>持有 VulkanGate 时预留，先计数再接触 vkdev，直到原生 net 真正销毁。</summary>
	internal void NotifyVulkanNetCreated()
	{
		if (_stopping) throw new ObjectDisposedException(nameof(NcnnLibrary));
		EnsureVulkanTeardownRegistered();
		Interlocked.Increment(ref _activeVulkanNets);
	}

	/// <summary>Vulkan 网络真正 NetDestroy 之后才注销；拿不到锁导致没销毁时绝不能调用，否则退出收尾会误判。</summary>
	internal static void NotifyVulkanNetDestroyed() => Interlocked.Decrement(ref _activeVulkanNets);

	/// <summary>
	/// 第一次真的启用 Vulkan 时挂一个进程退出钩子。实测：不显式销毁时，进程退出阶段
	/// ncnn 的 Vulkan 实例由驱动按不确定顺序清理，进程退出码是 0xC0000005（无托管异常、
	/// 无崩溃对话框内容）；销毁后退出码为 0。钩子只注册一次，销毁本身在 ncnn 内部是幂等的。
	/// </summary>
	internal void EnsureVulkanTeardownRegistered()
	{
		VulkanOwners[Handle] = this;
		if (Interlocked.Exchange(ref _teardownRegistered, 1) != 0)
		{
			return;
		}
		try
		{
			AppDomain.CurrentDomain.ProcessExit += static (_, _) => RunProcessExitTeardown();
		}
		catch
		{
		}
	}

	private static Action<string>? _teardownTrace;

	/// <summary>测试/诊断用：设置退出收尾跟踪回调（产品路径从不设置，默认 null）。</summary>
	internal static void SetTeardownTrace(Action<string>? trace) => _teardownTrace = trace;

	private static void Trace(string message)
	{
		Action<string>? trace = _teardownTrace;
		if (trace == null)
		{
			return;
		}
		try
		{
			trace(message);
			Console.Out.Flush();
		}
		catch
		{
		}
	}

	/// <summary>
	/// 进程退出收尾：只有在「所有 Vulkan net 都已 NetDestroy」时才销毁全局 Vulkan 实例。
	/// 实测（2026-12-13，RTX 4060 + ncnn 20240820）：
	/// · 所有 net 已 Dispose → 销毁实例 → 退出码 0；
	/// · 只要还有一个 Vulkan net 活着（哪怕完全空闲、哪怕不销毁实例）→ 进程退出码必为 0xC0000005，
	///   因为 ncnn 的 net 仍持有 vkdev/描述符，DLL 卸载阶段由驱动收尾就会踩空。
	/// 因此这里不能只是「跳过销毁」：先等 150ms 让正在收尾的 net 自然结束，再替调用方把仍存活的
	/// Vulkan net Dispose 掉（每个 net 内部最多等一小段推理锁），全部归零后才销毁全局实例；
	/// 实在收不干净（线程卡在原生推理里）才跳过销毁，交给 OS 回收整个进程。
	/// </summary>
	private static void RunProcessExitTeardown()
	{
		long deadline = Environment.TickCount64 + 3000;
		_stopping = true;
		if (!Monitor.TryEnter(VulkanGate, TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64))))
		{
			Volatile.Write(ref _teardownSkipped, 1);
			return;
		}
		NcnnLibrary[] owners;
		try
		{
			owners = new List<NcnnLibrary>(VulkanOwners.Values).ToArray();
		}
		finally { Monitor.Exit(VulkanGate); }
		NcnnNet.DisposeAllLiveVulkanNets(deadline);
		Trace($"after-dispose active={Volatile.Read(ref _activeVulkanNets)}");
		if (Volatile.Read(ref _activeVulkanNets) > 0)
		{
			Volatile.Write(ref _teardownSkipped, 1);
			Trace("skip-destroy");
			return;
		}
		Volatile.Write(ref _teardownSkipped, 0);
		foreach (var owner in owners) owner.DestroyVulkanGpuInstance();
		Trace("destroyed");
	}

	internal static MemoryNcnnRuntimeInfo Probe(MemoryVideoModelOptions options)
	{
		string path = Path.Combine(AppContext.BaseDirectory, "ncnn.dll");
		var searched = new List<string> { path };
		try { return Describe(LoadOrGet(path), options, searched, "ncnn C API 可用"); }
		catch (Exception ex)
		{
			return MemoryNcnnRuntimeInfo.Unavailable("内存模型运行库不可用，" + FirstLine(ex.Message), searched);
		}
	}

	private static MemoryNcnnRuntimeInfo Describe(NcnnLibrary lib, MemoryVideoModelOptions options, List<string> searched, string prefix)
	{
		bool vulkan;
		string vulkanText;
		if (!lib.VulkanExportsPresent)
		{
			vulkan = false;
			vulkanText = "Vulkan 不可用（运行库缺少 ncnn_option_set_use_vulkan_compute / ncnn_net_set_vulkan_device 导出）";
		}
		else if (options.UseVulkan)
		{
			// 只有确实要用 GPU 时才初始化 Vulkan 实例问设备数，纯 CPU 任务不碰 Vulkan。
			int count = lib.GpuCount;
			vulkan = count != 0;
			vulkanText = count > 0
				? $"Vulkan 可用（{count} 个 GPU 设备）"
				: count == 0
					? "Vulkan 不可用（本机没有可用 Vulkan GPU）"
					: "Vulkan 导出齐全（该运行库无 GPU 计数导出，实际设备在建模时核验）";
		}
		else
		{
			vulkan = true;
			vulkanText = "Vulkan 导出齐全（本次未请求 GPU，未初始化 Vulkan 实例）";
		}

		return new MemoryNcnnRuntimeInfo(true, lib.LibraryPath, lib.Version,
			$"{prefix}（{lib.LibraryPath}，版本 {lib.Version}；{vulkanText}）", searched, vulkan);
	}

	internal static NcnnLibrary Get(MemoryVideoModelOptions options)
	{
		MemoryNcnnRuntimeInfo memoryNcnnRuntimeInfo = Probe(options);
		if (!memoryNcnnRuntimeInfo.Available || memoryNcnnRuntimeInfo.Path == null)
		{
			throw new InvalidOperationException(memoryNcnnRuntimeInfo.Detail);
		}
		return LoadOrGet(memoryNcnnRuntimeInfo.Path);
	}

	private static NcnnLibrary LoadOrGet(string path)
	{
		string fullPath = Path.GetFullPath(path);
		lock (CacheLock)
		{
			if (Cache.TryGetValue(fullPath, out NcnnLibrary? value) && value != null)
			{
				return value;
			}
			NcnnLibrary ncnnLibrary = LoadUncached(fullPath);
			Cache[fullPath] = ncnnLibrary;
			return ncnnLibrary;
		}
	}

	private static NcnnLibrary LoadUncached(string fullPath)
	{
		if (!File.Exists(fullPath))
		{
			throw new FileNotFoundException("ncnn 运行库不存在", fullPath);
		}
		// 只加载随程序交付、ABI 已验证的运行库。绝不从用户工作目录或 PATH 搜索。
		using var dll = File.OpenRead(fullPath);
		if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dll)) !=
			"C20461065B3415E96AF585B9C7B7A722C251E28897005C8B2BA393541B76940B")
			throw new InvalidDataException("ncnn 运行库校验失败");
		nint handle = NativeLibrary.Load(fullPath);
		try
		{
			return Bind(handle, fullPath);
		}
		catch
		{
			try
			{
				NativeLibrary.Free(handle);
			}
			catch
			{
			}
			throw;
		}
	}

	private static NcnnLibrary Bind(nint handle, string path)
	{
		List<string> missing = new List<string>();
		NetCreateFn netCreate = Get<NetCreateFn>("ncnn_net_create");
		NetDestroyFn netDestroy = Get<NetDestroyFn>("ncnn_net_destroy");
		NetGetOptionFn netGetOption = Get<NetGetOptionFn>("ncnn_net_get_option");
		NetSetOptionFn netSetOption = Get<NetSetOptionFn>("ncnn_net_set_option");
		NetLoadParamMemoryFn netLoadParamMemory = Get<NetLoadParamMemoryFn>("ncnn_net_load_param_memory");
		NetLoadModelMemoryFn netLoadModelMemory = Get<NetLoadModelMemoryFn>("ncnn_net_load_model_memory");
		NetClearFn netClear = Get<NetClearFn>("ncnn_net_clear", required: false);
		NetGetInputCountFn netGetInputCount = Get<NetGetInputCountFn>("ncnn_net_get_input_count");
		NetGetInputNameFn netGetInputName = Get<NetGetInputNameFn>("ncnn_net_get_input_name");
		NetGetOutputCountFn netGetOutputCount = Get<NetGetOutputCountFn>("ncnn_net_get_output_count");
		NetGetOutputNameFn netGetOutputName = Get<NetGetOutputNameFn>("ncnn_net_get_output_name");
		NetRegisterCustomLayerFn netRegisterCustomLayer = Get<NetRegisterCustomLayerFn>("ncnn_net_register_custom_layer_by_type");
		OptionSetNumThreadsFn optionSetNumThreads = Get<OptionSetNumThreadsFn>("ncnn_option_set_num_threads");
		OptionSetUseVulkanFn optionSetUseVulkan = Get<OptionSetUseVulkanFn>("ncnn_option_set_use_vulkan_compute");
		OptionSetUseLocalPoolAllocatorFn optionSetUseLocalPoolAllocator = Get<OptionSetUseLocalPoolAllocatorFn>("ncnn_option_set_use_local_pool_allocator", required: false);
		NetSetVulkanDeviceFn netSetVulkanDevice = Get<NetSetVulkanDeviceFn>("ncnn_net_set_vulkan_device", required: false);
		OptionGetUseVulkanFn optionGetUseVulkan = Get<OptionGetUseVulkanFn>("ncnn_option_get_use_vulkan_compute", required: false);
		OptionSetUseFp16PackedFn optionSetUseFp16Packed = Get<OptionSetUseFp16PackedFn>("ncnn_option_set_use_fp16_packed", required: false);
		OptionSetUseFp16StorageFn optionSetUseFp16Storage = Get<OptionSetUseFp16StorageFn>("ncnn_option_set_use_fp16_storage", required: false);
		OptionSetUseFp16ArithmeticFn optionSetUseFp16Arithmetic = Get<OptionSetUseFp16ArithmeticFn>("ncnn_option_set_use_fp16_arithmetic", required: false);
		AllocatorCreatePoolFn allocatorCreatePool = Get<AllocatorCreatePoolFn>("ncnn_allocator_create_pool_allocator", required: false);
		OptionSetBlobAllocatorFn optionSetBlobAllocator = Get<OptionSetBlobAllocatorFn>("ncnn_option_set_blob_allocator", required: false);
		OptionSetWorkspaceAllocatorFn optionSetWorkspaceAllocator = Get<OptionSetWorkspaceAllocatorFn>("ncnn_option_set_workspace_allocator", required: false);
		LayerCreateFn layerCreate = Get<LayerCreateFn>("ncnn_layer_create");
		LayerDestroyFn layerDestroy = Get<LayerDestroyFn>("ncnn_layer_destroy");
		MatCreate1D createMat1D = Get<MatCreate1D>("ncnn_mat_create_1d");
		MatCreate3D createMat3D = Get<MatCreate3D>("ncnn_mat_create_3d");
		MatDestroyFn matDestroy = Get<MatDestroyFn>("ncnn_mat_destroy");
		MatGetDataFn matGetData = Get<MatGetDataFn>("ncnn_mat_get_data");
		MatGetChannelDataFn matGetChannelData = Get<MatGetChannelDataFn>("ncnn_mat_get_channel_data");
		MatGetWFn matGetW = Get<MatGetWFn>("ncnn_mat_get_w");
		MatGetHFn matGetH = Get<MatGetHFn>("ncnn_mat_get_h");
		MatGetCFn matGetC = Get<MatGetCFn>("ncnn_mat_get_c");
		MatGetCStepFn matGetCStep = Get<MatGetCStepFn>("ncnn_mat_get_cstep");
		MatGetElemPackFn matGetElemPack = Get<MatGetElemPackFn>("ncnn_mat_get_elempack");
		MatGetElemSizeFn matGetElemSize = Get<MatGetElemSizeFn>("ncnn_mat_get_elemsize");
		MatConvertPackingFn matConvertPacking = Get<MatConvertPackingFn>("ncnn_convert_packing");
		MatFillFloatFn matFillFloat = Get<MatFillFloatFn>("ncnn_mat_fill_float", required: false);
		ExtractorCreateFn extractorCreate = Get<ExtractorCreateFn>("ncnn_extractor_create");
		ExtractorDestroyFn extractorDestroy = Get<ExtractorDestroyFn>("ncnn_extractor_destroy");
		ExtractorInputFn extractorInput = Get<ExtractorInputFn>("ncnn_extractor_input");
		ExtractorExtractFn extractorExtract = Get<ExtractorExtractFn>("ncnn_extractor_extract");
		if (missing.Count > 0)
		{
			throw new EntryPointNotFoundException("ncnn 运行库缺少 C API 导出: " + string.Join(", ", missing));
		}
		string version = "unknown";
		if (NativeLibrary.TryGetExport(handle, "ncnn_version", out var address) && address != IntPtr.Zero)
		{
			try
			{
				version = Marshal.PtrToStringAnsi(Marshal.GetDelegateForFunctionPointer<NcnnVersionFn>(address)()) ?? "unknown";
			}
			catch
			{
				version = "unknown";
			}
		}
		NcnnLibrary library = new NcnnLibrary(handle, path, version, netCreate, netDestroy, netGetOption, netSetOption, netLoadParamMemory, netLoadModelMemory, netClear, netGetInputCount, netGetInputName, netGetOutputCount, netGetOutputName, netRegisterCustomLayer, optionSetNumThreads, optionSetUseVulkan, optionSetUseLocalPoolAllocator, optionSetUseFp16Packed, optionSetUseFp16Storage, optionSetUseFp16Arithmetic, allocatorCreatePool, optionSetBlobAllocator, optionSetWorkspaceAllocator, layerCreate, layerDestroy, createMat1D, createMat3D, matDestroy, matGetData, matGetChannelData, matGetW, matGetH, matGetC, matGetCStep, matGetElemPack, matGetElemSize, matConvertPacking, matFillFloat, extractorCreate, extractorDestroy, extractorInput, extractorExtract);

		// Vulkan 相关能力全部可选：官方 20240820 C API 有 ncnn_net_set_vulkan_device，
		// 但没有 ncnn_get_gpu_count；ncnn 只导出 get_gpu_count() 的 C++ 修饰名。
		// 有则用于提前判断设备数，无则退化为「导出齐全即可尝试，建模后再核验」。
		library.NetSetVulkanDevice = netSetVulkanDevice;
		library.OptionGetUseVulkan = optionGetUseVulkan;
		library._getGpuCount = GetOptionalDecorated<NcnnGpuCountFn>("?get_gpu_count@ncnn@@YAHXZ");
		library._getGpuInfo = GetOptionalDecorated<NcnnGetGpuInfoFn>("?get_gpu_info@ncnn@@YAAEBVGpuInfo@1@H@Z");
		library._gpuInfoDeviceName = GetOptionalDecorated<GpuInfoDeviceNameFn>("?device_name@GpuInfo@ncnn@@QEBAPEBDXZ");
		library._destroyGpuInstance = GetOptionalDecorated<DestroyGpuInstanceFn>("?destroy_gpu_instance@ncnn@@YAXXZ");
		return library;

		T? GetOptionalDecorated<T>(string name) where T : Delegate
		{
			if (NativeLibrary.TryGetExport(handle, name, out var address3) && address3 != IntPtr.Zero)
			{
				try
				{
					return Marshal.GetDelegateForFunctionPointer<T>(address3);
				}
				catch
				{
					return null;
				}
			}
			return null;
		}

		T Get<T>(string name, bool required = true) where T : notnull, Delegate
		{
			if (NativeLibrary.TryGetExport(handle, name, out var address2) && address2 != IntPtr.Zero)
			{
				return Marshal.GetDelegateForFunctionPointer<T>(address2);
			}
			if (required)
			{
				missing.Add(name);
			}
			// 可选导出缺失时按契约“优雅忽略”：调用方一律按可空字段使用。
			return null!;
		}
	}

	private static string FirstLine(string? text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		int num = text.IndexOfAny(new char[2] { '\r', '\n' });
		if (num < 0)
		{
			return text;
		}
		return text.Substring(0, num);
	}
}

/// <summary>Runtime probe facade: read-only probing, never touches image data.</summary>
internal static class MemoryNcnnRuntime
{
	internal static MemoryNcnnRuntimeInfo Probe(MemoryVideoModelOptions options) => NcnnLibrary.Probe(options);

	internal static NcnnLibrary Get(MemoryVideoModelOptions options) => NcnnLibrary.Get(options);

	/// <summary>收尾：若本进程真的用过 Vulkan，就显式销毁 ncnn 的全局 Vulkan 实例。失败不影响业务。</summary>
	internal static void TryDestroyVulkanGpuInstance(MemoryVideoModelOptions options)
	{
		try
		{
			// 还有活跃 Vulkan net 时销毁全局实例会让它的 vkdev 变悬空指针（实测退出必 0xC0000005），
			// 因此这里明确拒绝；调用方应先 Dispose 全部内存模型，再调用本方法。
			if (!NcnnLibrary.Get(options).TryDestroyIdleVulkanInstance())
			{
				options.Log?.Invoke("[内存模型] 仍有活跃 Vulkan 网络，拒绝销毁全局 Vulkan 实例（先 Dispose 内存模型）");
				return;
			}
		}
		catch
		{
		}
	}
}
