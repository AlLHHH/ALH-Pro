using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace ALHPro;

internal sealed class NcnnNet : IDisposable
{
	internal sealed class CustomLayerContext
	{
		internal readonly NcnnLibrary Lib;

		internal readonly nint Allocator;

		internal CustomLayerContext(NcnnLibrary lib, nint allocator)
		{
			Lib = lib;
			Allocator = allocator;
		}
	}

	private readonly NcnnLibrary _lib;

	private readonly nint _net;

	private readonly nint _opt;

	// 构造、加载与销毁独占写锁；多线程并发 Tile 推理共享读锁（允许同一 Net 并行执行多个 Extractor）。
	private readonly ReaderWriterLockSlim _gate = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);

	private readonly List<nint> _nativeStrings = new List<nint>();

	private string[] _inputNames = Array.Empty<string>();

	private nint[] _inputNamePtrs = Array.Empty<nint>();

	private string _outputName = "";

	private nint _outputNamePtr;

	private GCHandle _factoryContext;

	// ncnn 的部分层会在 load_model 之后继续引用权重内存；若只临时 pin 权重文件字节，
	// GC 搬移后第二次推理会读到已失效的地址（表现为 NaN 或 0xC0000005）。整个 net 生命周期保持 pin。
	private GCHandle _binPin;

	private nint _allocator;

	private readonly Action<string>? _log;

	private volatile bool _disposed;

	private bool _vulkanNetRegistered;

	private int _disposeState;

	private static readonly object LiveLock = new object();

	private static readonly List<NcnnNet> LiveVulkanNets = new List<NcnnNet>();

	/// <summary>
	/// 进程退出路径：替调用方没来得及 Dispose 的 Vulkan net 收尾（每个 net 内部最多等一小段推理锁），
	/// 全部销毁成功后退出收尾才能安全销毁全局 Vulkan 实例；否则宁可跳过销毁交给 OS。
	/// </summary>
	internal static void DisposeAllLiveVulkanNets(long deadline)
	{
		NcnnNet[] snapshot;
		if (!Monitor.TryEnter(LiveLock, TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64)))) return;
		try { snapshot = LiveVulkanNets.ToArray(); }
		finally { Monitor.Exit(LiveLock); }
		// 先通知所有网络停止接纳。超时的网络由最后退出加载或推理的线程重试。
		foreach (var net in snapshot) net.RequestDispose();
		foreach (var net in snapshot)
		{
			long remaining = Math.Max(0, deadline - Environment.TickCount64);
			net.TryDispose(TimeSpan.FromMilliseconds(remaining));
		}
	}

	internal IReadOnlyList<string> InputNames => _inputNames;

	internal string OutputName => _outputName;

	internal int InputCount => _inputNames.Length;

	/// <summary>本 net 是否真的跑在 Vulkan GPU 上（true 时 VulkanDeviceIndex 就是实际 GPU 索引）。</summary>
	internal bool UsesVulkan { get; private set; }

	/// <summary>启用 Vulkan 时为实际绑定的 GPU 索引，CPU 时为 -1。</summary>
	internal int VulkanDeviceIndex { get; private set; } = -1;

	/// <summary>启用 Vulkan 时由 ncnn.dll 实际回报的显卡名（未知时为空）。</summary>
	internal string VulkanDeviceName { get; private set; } = "";

	internal string BackendName => UsesVulkan
		? (string.IsNullOrEmpty(VulkanDeviceName) ? $"Vulkan GPU #{VulkanDeviceIndex}" : $"Vulkan GPU #{VulkanDeviceIndex} ({VulkanDeviceName})")
		: "CPU";

	internal NcnnNet(NcnnLibrary lib, IReadOnlyList<string> customLayers, MemoryVideoModelOptions options)
	{
		_lib = lib;
		_log = options.Log;
		_net = lib.NetCreate();
		if (_net == IntPtr.Zero)
		{
			throw new InvalidOperationException("ncnn_net_create 返回空指针");
		}
		_gate.EnterWriteLock();
		try
		{
			_opt = lib.NetGetOption(_net);
			if (_opt == IntPtr.Zero)
			{
				throw new InvalidOperationException("ncnn_net_get_option 返回空指针");
			}
			_allocator = lib.SharedAllocator;
			int threads = ((options.Threads > 0) ? Math.Clamp(options.Threads, 1, 32) : Math.Clamp(Environment.ProcessorCount, 1, 16));
			lib.OptionSetNumThreads(_opt, threads);
			if (_allocator != IntPtr.Zero && lib.OptionSetBlobAllocator != null)
			{
				// CPU 侧池分配器只服务主机内存；Vulkan 模式下设备内存由 ncnn/驱动自己管，
				// 两者混用是安全的（设备结果回读时仍用这份池，减少逐帧分配）。
				lib.OptionSetBlobAllocator(_opt, _allocator);
				lib.OptionSetWorkspaceAllocator?.Invoke(_opt, _allocator);
			}

			// Vulkan 初始化顺序不能变（顺序错了权重与算子管线会悄悄留在 CPU）：
			// 1) 在 net 自己的 option 上打开 use_vulkan_compute；
			// 2) 在 net 上绑定目标 Vulkan 设备；
			// 3) 最后才 load_param / load_model，让权重与 Vulkan 管线直接面向目标卡编译上传。
			if (options.UseVulkan)
			{
				EnableVulkanOrFallback(options);
				if (UsesVulkan)
				{
					// 启用本地池分配器，实测可减少分块与整帧切换时的 Vulkan 分配开销
					_lib.OptionSetUseLocalPoolAllocator?.Invoke(_opt, 1);
				}
			}
			else
			{
				lib.OptionSetUseVulkan(_opt, 0);
			}

			// fp16 策略（2026-12-13 本机实测依据）：
			// · CPU：三档全关，保持既有 CPU FP32 结果与跨机型一致性。
			// · Vulkan：packed/storage 打开（ncnn Vulkan 默认也是 1/1），arithmetic 强制关闭，
			//   避免个别层 fp16 累加出现 NaN/色偏；随包 20240820 C API 不导出 fp16 设置函数，
			//   这三个调用在该运行库上是空操作（默认值即 packed=1 / storage=1 / arithmetic=0），
			//   有导出时按上面策略显式下发，避免被未来运行库换成更激进的默认值。
			int fp16 = UsesVulkan ? 1 : 0;
			lib.OptionSetUseFp16Packed?.Invoke(_opt, fp16);
			lib.OptionSetUseFp16Storage?.Invoke(_opt, fp16);
			lib.OptionSetUseFp16Arithmetic?.Invoke(_opt, 0);
			if (customLayers.Count <= 0)
			{
				return;
			}
			CustomLayerContext value = new CustomLayerContext(lib, _allocator);
			_factoryContext = GCHandle.Alloc(value);
			nint userdata = GCHandle.ToIntPtr(_factoryContext);
			foreach (string customLayer in customLayers)
			{
				nint num = Marshal.StringToHGlobalAnsi(customLayer);
				_nativeStrings.Add(num);
				lib.NetRegisterCustomLayer(_net, num, NcnnWarpLayer.CreatorPtr, NcnnWarpLayer.DestroyerPtr, userdata);
			}
		}
		catch
		{
			RequestDispose();
			throw;
		}
		finally { EndWriteUse(); }
	}

	/// <summary>
	/// 按选项启用 Vulkan；失败时：RequireVulkan=true 抛明确异常（绝不静默降级），
	/// 否则记录原因并保持 CPU 路径（option 里的 use_vulkan_compute 必须显式关回 0）。
	/// </summary>
	private void EnableVulkanOrFallback(MemoryVideoModelOptions options)
	{
		int gpuIndex = options.GpuId >= 0 ? options.GpuId : 0;
		string failReason;
		if (!_lib.VulkanExportsPresent || _lib.NetSetVulkanDevice == null)
		{
			failReason = "ncnn 运行库缺少 Vulkan C 导出（ncnn_option_set_use_vulkan_compute / ncnn_net_set_vulkan_device）";
		}
		else
		{
			int gpuCount = _lib.GpuCount;
			if (gpuCount == 0)
			{
				failReason = "本机没有可用 Vulkan GPU（ncnn get_gpu_count=0）";
			}
			else
			{
				var ncnnDevices = _lib.EnumerateVulkanDevices();
				if (ncnnDevices.Count > 0)
				{
					var summary = new string[ncnnDevices.Count];
					for (int i = 0; i < ncnnDevices.Count; i++)
						summary[i] = $"#{ncnnDevices[i].Id} {ncnnDevices[i].Name}";
					_log?.Invoke($"[内存模型] ncnn.dll 枚举 Vulkan 设备: {string.Join(" / ", summary)}");
				}
				var resolved = AlhPro.Core.MemoryVideoLimits.ResolveNcnnDeviceIndex(gpuIndex, options.ExpectedGpuName, ncnnDevices);
				if (resolved.Rejected)
				{
					failReason = resolved.Reason;
				}
				else if (gpuCount > 0 && (resolved.DeviceIndex < 0 || resolved.DeviceIndex >= gpuCount))
				{
					failReason = $"请求的 Vulkan 设备索引 {resolved.DeviceIndex} 越界（本机只有 {gpuCount} 个）";
				}
				else
				{
					int actualGpu = resolved.DeviceIndex;
					if (resolved.Remapped && !string.IsNullOrEmpty(resolved.Reason))
						_log?.Invoke($"[内存模型] 设备重定位：{resolved.Reason}");
					lock (NcnnLibrary.VulkanGate)
					{
						_lib.NotifyVulkanNetCreated();
						_vulkanNetRegistered = true;
						RegisterLiveVulkanNet(this);
					}
					_lib.OptionSetUseVulkan(_opt, 1);
					_lib.NetSetVulkanDevice(_net, actualGpu);
					if (_lib.OptionGetUseVulkan != null && _lib.OptionGetUseVulkan(_opt) == 0)
					{
						failReason = "ncnn_option_set_use_vulkan_compute 未生效";
					}
					else
					{
						UsesVulkan = true;
						VulkanDeviceIndex = actualGpu;
						VulkanDeviceName = resolved.DeviceName;
						string devLabel = string.IsNullOrEmpty(VulkanDeviceName)
							? $"GPU #{actualGpu}"
							: $"GPU #{actualGpu} ({VulkanDeviceName})";
						_log?.Invoke($"[内存模型] Vulkan 已启用：{devLabel}（共 {((gpuCount > 0) ? gpuCount : 1)} 个设备）");
						return;
					}
					// 启用核验失败：把 option 关回 0，避免出现「半开」的 Vulkan 状态。
					_lib.OptionSetUseVulkan(_opt, 0);
				}
			}
		}

		if (options.RequireVulkan)
		{
			throw new InvalidOperationException($"Vulkan 强制模式失败：{failReason}；RequireVulkan=true 时拒绝静默降级到 CPU");
		}
		UsesVulkan = false;
		VulkanDeviceIndex = -1;
		VulkanDeviceName = "";
		_log?.Invoke($"[内存模型] Vulkan 不可用，已安全降级 CPU：{failReason}");
	}


	private void RefreshIo()
	{
		if (_inputNames.Length != 0)
		{
			return;
		}
		int num = _lib.NetGetInputCount(_net);
		if (num <= 0)
		{
			throw new InvalidOperationException("ncnn 网络没有输入（param 是否已成功装载？）");
		}
		_inputNames = new string[num];
		_inputNamePtrs = new nint[num];
		for (int i = 0; i < num; i++)
		{
			string text = Marshal.PtrToStringAnsi(_lib.NetGetInputName(_net, i)) ?? "";
			if (text.Length == 0)
			{
				throw new InvalidOperationException($"ncnn 网络第 {i} 个输入名为空");
			}
			_inputNames[i] = text;
			nint num2 = Marshal.StringToHGlobalAnsi(text);
			_nativeStrings.Add(num2);
			_inputNamePtrs[i] = num2;
		}
		if (_lib.NetGetOutputCount(_net) <= 0)
		{
			throw new InvalidOperationException("ncnn 网络没有输出");
		}
		nint ptr = _lib.NetGetOutputName(_net, 0);
		_outputName = Marshal.PtrToStringAnsi(ptr) ?? "";
		if (_outputName.Length == 0)
		{
			throw new InvalidOperationException("ncnn 网络第一个输出名为空");
		}
		_outputNamePtr = Marshal.StringToHGlobalAnsi(_outputName);
		_nativeStrings.Add(_outputNamePtr);
	}

	internal void LoadModel(string paramPath, string binPath)
	{
		// ncnn 的内存接口只接收指针，截断或不配套的权重可能在返回消费长度前读越界。
		// 在托管侧先核对随包 param + bin 配对，版本不同交回文件兼容路线。
		string key = Path.GetFileNameWithoutExtension(paramPath);
		if (key == "flownet") key = Path.GetFileName(Path.GetDirectoryName(paramPath)) ?? "";
		string expected = key.ToLowerInvariant() switch
		{
			"up2x-conservative" => "84AEA89479BEC30DF378CD357DE40E49CDC25D71EEB7D99B249F0608F9EB9557",
			"up2x-denoise3x" => "F13272E68DC1E51DEFEC0FE745F57A35E6DF837A04295CB6C4987E882389BA74",
			"up2x-no-denoise" => "DCFAAE0F963EB8388FFFD07D3E488B6C79F0A0F1C0714A9DDD6BABB2F41EAF24",
			"up3x-conservative" => "57370BB81E86866A16ED8F98EC9E5D51B9595CACFFEC9D24DE818ABA42464D5F",
			"up3x-denoise3x" => "FC5BDE5FD60AC991E483B5E082065BCD46C9FA2469326363692F814916B63D6F",
			"up3x-no-denoise" => "EFF7481A19B4AF59F96AF3C0DD91C3D33DEC84F725C8090AC7E691FBCB421C7B",
			"up4x-conservative" => "F2421A37F83C1AC3748174992CD4CF1E87ACC46382381DAB8DA6A046649A9B39",
			"up4x-denoise3x" => "ECD84D4E7DC8FB422BE81D874D4CB2672BBA59247960E81D48C068EACA390AAF",
			"up4x-no-denoise" => "7D2BC43A44E595440BE323E463252D250C821443BEA92774CBCA6FE7A6C30D06",
			"realesr-animevideov3-x2" => "EA8B9BA4D93A0CC2BBA7BACC9C4E3A20C618A76917A5560CBC1360C16E212280",
			"realesr-animevideov3-x3" => "5A58498BC14D67D8F9D482D6B324AA33B6DB011998820203E359D0B418F10540",
			"realesr-animevideov3-x4" => "6BF6FABD8D2C5D854F5F1FF69BBC8C8E69FFD55CB3D5A72018EBC328284B22C6",
			"realesr-general-wdn-x4v3" => "D3DC92ACE48CB4FCB0D8D3C84BEC5055F69727F1A013617AE9B7EB72AD4086D0",
			"realesr-general-x4v3" => "74BC4576DBD58D4C7C6F5E3C563353079CA98E1BF6B4FA996C65A3C35C390F66",
			"realesrgan-x4plus-anime" => "3946C072129FA71E38C2D2F2A63BB4DB67D3981622D693DE24E59DE5E5CF2445",
			"realesrgan-x4plus" => "E0ADBAF6C011EABE0E70B7DA569482465BAE42EBA7A86EF58E23D0917F5C5EDC",
			"rife-v4.13" => "16DB145BADBD450360173D51105DF0DF51E67C975FEEB5A4AFD2A2481ACB21C8",
			"rife-v4.26" => "CCB97BC395FE88CC4E9A739F58B23E2BB1DFD6DAC53184BF8D6E9A36FD62EA53",
			"rife-v4.6" => "FC4EB290E85F00AEE2121A4A59558A4127E18D67C492CCD05B936FC0FBF34173",
			_ => throw new InvalidDataException("未验证的模型文件")
		};
		if (new FileInfo(paramPath).Length > 4 * 1024 * 1024 || new FileInfo(binPath).Length > 256 * 1024 * 1024)
			throw new InvalidDataException("模型文件过大");
		byte[] param = File.ReadAllBytes(paramPath);
		byte[] array = File.ReadAllBytes(binPath);
		using var digest = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
		digest.AppendData(param);
		digest.AppendData(array);
		if (Convert.ToHexString(digest.GetHashAndReset()) != expected)
			throw new InvalidDataException($"{key} 不是已验证的随包模型组合");
		LoadModel(param, array);
		_log?.Invoke($"[内存模型] 装载 {Path.GetFileName(paramPath)} + {Path.GetFileName(binPath)}（{(double)array.Length / 1024.0 / 1024.0:0.0} MB）");
	}

	private void LoadModel(byte[] param, byte[] bin)
	{
		_gate.EnterWriteLock();
		try
		{
			ThrowIfDisposed();
			LoadModelCore(param, bin);
		}
		finally { EndWriteUse(); }
	}

	private void LoadModelCore(byte[] param, byte[] bin)
	{
		if (param == null || param.Length == 0)
		{
			throw new ArgumentException("param 为空", "param");
		}
		if (bin == null || bin.Length == 0)
		{
			throw new ArgumentException("bin 为空", "bin");
		}
		nint num = Marshal.AllocHGlobal(param.Length + 1);
		try
		{
			Marshal.Copy(param, 0, num, param.Length);
			Marshal.WriteByte(num, param.Length, 0);
			int num2 = _lib.NetLoadParamMemory(_net, num);
			if (num2 != 0)
			{
				throw new InvalidOperationException($"ncnn_net_load_param_memory 失败({num2})");
			}
		}
		finally
		{
			Marshal.FreeHGlobal(num);
		}
		if (_binPin.IsAllocated)
		{
			_binPin.Free();
		}
		_binPin = GCHandle.Alloc(bin, GCHandleType.Pinned);
		long num3 = (long)_lib.NetLoadModelMemory(_net, _binPin.AddrOfPinnedObject());
		if (num3 != bin.Length)
		{
			throw new InvalidOperationException($"ncnn_net_load_model_memory 只消费 {num3}/{bin.Length} 字节，拒绝半截权重");
		}
		RefreshIo();
	}

	internal float[] Run(IReadOnlyList<NcnnMat> inputs, CancellationToken ct, ref float[] array, out int outW, out int outH, out int outC)
	{
		int capW = 0, capH = 0, capC = 0;
		float[] result = array;
		RunAndConsume(inputs, ct, (dataPtr, w, h, c, cstep) =>
		{
			long plane = (long)w * h;
			if (result.Length < plane * c) result = new float[checked((int)(plane * c))];
			for (int j = 0; j < c; j++)
			{
				checked
				{
					Marshal.Copy(IntPtr.Add(dataPtr, (int)(j * cstep * 4)), result, (int)(j * plane), (int)plane);
				}
			}
			capW = w;
			capH = h;
			capC = c;
		});
		array = result;
		outW = capW;
		outH = capH;
		outC = capC;
		return array;
	}

	/// <summary>
	/// 执行推理并在释放原生输出 Mat 前把 (dataPtr, w, h, c, cstep) 直接交给消费回调，
	/// 避免高分辨率下逐帧高达数十 MB 的 Marshal.Copy 托管数组往返。
	/// </summary>
	internal void RunAndConsume(IReadOnlyList<NcnnMat> inputs, CancellationToken ct, Action<nint, int, int, int, long> consume)
	{
		ThrowIfDisposed();
		if (_inputNames.Length == 0)
		{
			throw new InvalidOperationException("模型尚未装载（未调用 LoadModel）");
		}
		if (inputs.Count != _inputNames.Length)
		{
			throw new InvalidOperationException($"输入数量不匹配：模型需要 {_inputNames.Length} 个，实际 {inputs.Count} 个");
		}
		EnterReadUse(ct);
		nint zero = IntPtr.Zero;
		nint mat = IntPtr.Zero;
		nint dst = IntPtr.Zero;
		try
		{
			ThrowIfDisposed();
			ct.ThrowIfCancellationRequested();
			// 每次推理新建 extractor：缓存 extractor 会复用上一次的 blob，导致 RIFE 不同 t 输出相同。
			zero = _lib.ExtractorCreate(_net);
			if (zero == IntPtr.Zero)
			{
				throw new InvalidOperationException("ncnn_extractor_create 返回空指针");
			}
			for (int i = 0; i < inputs.Count; i++)
			{
				ct.ThrowIfCancellationRequested();
				int num2 = _lib.ExtractorInput(zero, _inputNamePtrs[i], inputs[i].Ptr);
				if (num2 != 0)
				{
					throw new InvalidOperationException($"ncnn_extractor_input({_inputNames[i]}) 失败({num2})");
				}
			}
			int num3 = _lib.ExtractorExtract(zero, _outputNamePtr, out mat);
			if (num3 != 0 || mat == IntPtr.Zero)
			{
				throw new InvalidOperationException($"ncnn_extractor_extract({_outputName}) 失败({num3})");
			}
			nint mat2 = mat;
			int num4 = _lib.MatGetElemPack(mat);
			if (num4 != 1)
			{
				_lib.MatConvertPacking(mat, out dst, 1, _opt);
				if (dst == IntPtr.Zero)
				{
					throw new InvalidOperationException($"输出为打包布局(elempack={num4})且解包失败");
				}
				mat2 = dst;
			}
			ulong num5 = _lib.MatGetElemSize(mat2);
			if (num5 != 4)
			{
				throw new InvalidOperationException($"输出元素不是 fp32(elemsize={num5})");
			}
			int num6 = _lib.MatGetW(mat2);
			int num7 = _lib.MatGetH(mat2);
			int num8 = _lib.MatGetC(mat2);
			if (num6 <= 0 || num7 <= 0 || num8 <= 0)
			{
				throw new InvalidOperationException($"输出尺寸异常 {num6}x{num7}x{num8}");
			}
			long num9 = (long)_lib.MatGetCStep(mat2);
			long num10 = (long)num6 * (long)num7;
			if (num9 < num10)
			{
				throw new InvalidOperationException($"输出通道步长异常 cstep={num9}, plane={num10}");
			}
			nint num11 = _lib.MatGetData(mat2);
			if (num11 == IntPtr.Zero)
			{
				throw new InvalidOperationException("输出 Mat 取不到数据指针（GPU 结果未回读到 CPU）");
			}
			if (num10 * num8 > 536870911)
			{
				throw new InvalidOperationException($"输出过大 {num6}x{num7}x{num8}");
			}
			consume(num11, num6, num7, num8, num9);
		}
		finally
		{
			if (dst != IntPtr.Zero)
			{
				try
				{
					_lib.MatDestroy(dst);
				}
				catch
				{
				}
			}
			if (mat != IntPtr.Zero)
			{
				try
				{
					_lib.MatDestroy(mat);
				}
				catch
				{
				}
			}
			if (zero != IntPtr.Zero)
			{
				try
				{
					_lib.ExtractorDestroy(zero);
				}
				catch
				{
				}
			}
			EndReadUse();
		}
	}

	internal NcnnMat CreateMat3D(int w, int h, int c)
	{
		return NcnnMat.Create3D(_lib, w, h, c, _allocator);
	}

	internal NcnnMat CreateMat1D(int w)
	{
		return NcnnMat.Create1D(_lib, w, _allocator);
	}

	private void ThrowIfDisposed()
	{
		if (_disposed || Volatile.Read(ref _disposeState) != 0)
		{
			throw new ObjectDisposedException("NcnnNet");
		}
	}

	private static void RegisterLiveVulkanNet(NcnnNet net)
	{
		lock (LiveLock)
		{
			LiveVulkanNets.Add(net);
		}
	}

	private static void UnregisterLiveVulkanNet(NcnnNet net)
	{
		lock (LiveLock)
		{
			LiveVulkanNets.Remove(net);
		}
	}

	/// <summary>只在原生 net 真的销毁成功后注销 Vulkan 活跃计数（保证退出收尾判断准确）。</summary>
	private void ReleaseVulkanRegistration()
	{
		UnregisterLiveVulkanNet(this);
		if (!_vulkanNetRegistered)
		{
			return;
		}
		_vulkanNetRegistered = false;
		NcnnLibrary.NotifyVulkanNetDestroyed();
	}

	private void RequestDispose() => Interlocked.Exchange(ref _disposeState, 1);

	private void EnterReadUse(CancellationToken ct)
	{
		while (!_gate.TryEnterReadLock(50))
		{
			ct.ThrowIfCancellationRequested();
			ThrowIfDisposed();
		}
	}

	private void EndReadUse()
	{
		_gate.ExitReadLock();
		if (Volatile.Read(ref _disposeState) != 0) TryDispose(TimeSpan.Zero);
	}

	private void EndWriteUse()
	{
		_gate.ExitWriteLock();
		if (Volatile.Read(ref _disposeState) != 0) TryDispose(TimeSpan.Zero);
	}

	public void Dispose()
	{
		RequestDispose();
		if (!TryDispose(TimeSpan.FromSeconds(10)))
			_log?.Invoke("[内存模型] 暂未释放网络，保留原生 net 与 Vulkan 活跃计数，待推理完成后重试");
	}

	private bool TryDispose(TimeSpan remaining)
	{
		if (_disposed) return true;
		if (!_gate.TryEnterWriteLock(remaining)) return false;
		try
		{
			if (_disposed) return true;
			try
			{
				if (_net != IntPtr.Zero) _lib.NetDestroy(_net);
			}
			catch
			{
				return false;
			}
			_disposed = true;
			ReleaseVulkanRegistration();
			if (_binPin.IsAllocated)
			{
				_binPin.Free();
			}
			if (_factoryContext.IsAllocated)
			{
				_factoryContext.Free();
			}
			foreach (nint nativeString in _nativeStrings)
			{
				try
				{
					Marshal.FreeHGlobal(nativeString);
				}
				catch
				{
				}
			}
			_nativeStrings.Clear();
			return true;
		}
		finally
		{
			// 排队中的调用仍须取得锁并检查停止标记，不能提前 Dispose 读写锁。
			_gate.ExitWriteLock();
		}
	}
}

internal sealed class NcnnMat : IDisposable
{
	private readonly NcnnLibrary _lib;

	internal readonly nint Ptr;

	internal readonly int Width;

	internal readonly int Height;

	internal readonly int Channels;

	private NcnnMat(NcnnLibrary lib, nint ptr, int w, int h, int c)
	{
		_lib = lib;
		Ptr = ptr;
		Width = w;
		Height = h;
		Channels = c;
	}

	internal static NcnnMat Create3D(NcnnLibrary lib, int w, int h, int c, nint allocator)
	{
		nint num = lib.CreateMat3D(w, h, c, allocator);
		if (num == IntPtr.Zero)
		{
			throw new OutOfMemoryException($"ncnn_mat_create_3d({w},{h},{c}) 失败");
		}
		return new NcnnMat(lib, num, w, h, c);
	}

	internal static NcnnMat Create1D(NcnnLibrary lib, int w, nint allocator)
	{
		nint num = lib.CreateMat1D(w, allocator);
		if (num == IntPtr.Zero)
		{
			throw new OutOfMemoryException($"ncnn_mat_create_1d({w}) 失败");
		}
		return new NcnnMat(lib, num, w, 1, 1);
	}

	internal unsafe void WriteNchw(ReadOnlySpan<float> nchw)
	{
		long num = (long)Width * (long)Height;
		if (nchw.Length < num * Channels)
		{
			throw new ArgumentException($"输入张量不足: {nchw.Length} < {num * Channels}", "nchw");
		}
		long num2 = (long)_lib.MatGetCStep(Ptr);
		if (num2 < num)
		{
			throw new InvalidOperationException($"输入通道步长异常 cstep={num2}, plane={num}");
		}
		fixed (float* ptr2 = nchw)
		{
			for (int i = 0; i < Channels; i++)
			{
				nint num3 = _lib.MatGetChannelData(Ptr, i);
				if (num3 == IntPtr.Zero)
				{
					throw new InvalidOperationException($"输入 Mat 通道 {i} 取不到数据指针");
				}
				void* ptr = (void*)num3;
				new Span<byte>(ptr, checked((int)(num2 * 4))).Clear();
				Buffer.MemoryCopy(ptr2 + i * num, ptr, num * 4, num * 4);
			}
		}
	}

	/// <summary>直接将 RGB24 分块写入原生 3 通道 NCHW Mat（零托管 float[] 中转、零预清零，按需启用行并行）。</summary>
	internal unsafe void WriteRgbTile(byte[] rgb, int fullW, int fullH, int x0, int y0, int tileW, int tileH, int padLeft, int padTop, bool allowParallel = true)
	{
		if (Channels != 3)
		{
			throw new InvalidOperationException($"WriteRgbTile 仅支持 3 通道 Mat，实际 {Channels}");
		}
		if (Width < tileW + padLeft || Height < tileH + padTop)
		{
			throw new ArgumentException($"tensor {Width}x{Height} 小于块 {tileW}x{tileH}+pad({padLeft},{padTop})");
		}
		long cstep = (long)_lib.MatGetCStep(Ptr);
		long plane = (long)Width * Height;
		if (cstep < plane)
		{
			throw new InvalidOperationException($"输入通道步长异常 cstep={cstep}, plane={plane}");
		}
		nint p0 = _lib.MatGetChannelData(Ptr, 0);
		nint p1 = _lib.MatGetChannelData(Ptr, 1);
		nint p2 = _lib.MatGetChannelData(Ptr, 2);
		if (p0 == IntPtr.Zero || p1 == IntPtr.Zero || p2 == IntPtr.Zero)
		{
			throw new InvalidOperationException("输入 Mat 通道指针为空");
		}
		int maxX = x0 + tileW - 1;
		int maxY = y0 + tileH - 1;
		int innerStartX = padLeft;
		int innerEndX = padLeft + tileW;
		int w = Width;
		int h = Height;
		const float inv255 = 1f / 255f;

		fixed (byte* rgbBase = rgb)
		{
			byte* srcBase = rgbBase;
			float* c0Base = (float*)p0;
			float* c1Base = (float*)p1;
			float* c2Base = (float*)p2;

			void WriteRow(int ty)
			{
				int sy = y0 + ty - padTop;
				if (sy < y0) sy = y0; else if (sy > maxY) sy = maxY;
				byte* srcRow = srcBase + (long)sy * fullW * 3;
				int dstOff = ty * w;
				float* rPtr = c0Base + dstOff;
				float* gPtr = c1Base + dstOff;
				float* bPtr = c2Base + dstOff;

				int tx = 0;
				// 左侧 padding：按 x0 边缘复制
				if (innerStartX > 0)
				{
					byte* edge = srcRow + x0 * 3;
					float er = edge[0] * inv255;
					float eg = edge[1] * inv255;
					float eb = edge[2] * inv255;
					for (; tx < innerStartX; tx++)
					{
						rPtr[tx] = er;
						gPtr[tx] = eg;
						bPtr[tx] = eb;
					}
				}
				// 中间有效像素：无分支连续读取
				byte* p = srcRow + x0 * 3;
				for (; tx < innerEndX; tx++, p += 3)
				{
					rPtr[tx] = p[0] * inv255;
					gPtr[tx] = p[1] * inv255;
					bPtr[tx] = p[2] * inv255;
				}
				// 右侧 padding：按 maxX 边缘复制
				if (tx < w)
				{
					byte* edge = srcRow + maxX * 3;
					float er = edge[0] * inv255;
					float eg = edge[1] * inv255;
					float eb = edge[2] * inv255;
					for (; tx < w; tx++)
					{
						rPtr[tx] = er;
						gPtr[tx] = eg;
						bPtr[tx] = eb;
					}
				}
			}

			if (allowParallel && h >= 128)
			{
				System.Threading.Tasks.Parallel.For(0, h, WriteRow);
			}
			else
			{
				for (int ty = 0; ty < h; ty++) WriteRow(ty);
			}
		}
	}

	/// <summary>快速填充全部元素为同一浮点值（优先调用 ncnn_mat_fill_float，无导出时回退 Span.Fill）。</summary>
	internal unsafe void Fill(float value)
	{
		if (_lib.MatFillFloat != null)
		{
			_lib.MatFillFloat(Ptr, value);
			return;
		}
		long cstep = (long)_lib.MatGetCStep(Ptr);
		long plane = (long)Width * Height;
		if (cstep < plane)
		{
			throw new InvalidOperationException($"填充步长异常 cstep={cstep}, plane={plane}");
		}
		for (int i = 0; i < Channels; i++)
		{
			nint ptr = _lib.MatGetChannelData(Ptr, i);
			if (ptr == IntPtr.Zero) throw new InvalidOperationException($"Mat 通道 {i} 取不到数据指针");
			new Span<float>((void*)ptr, checked((int)plane)).Fill(value);
		}
	}

	internal unsafe void WriteSingle(float value)
	{
		nint num = _lib.MatGetData(Ptr);
		if (num == IntPtr.Zero)
		{
			throw new InvalidOperationException("1D Mat 取不到数据指针");
		}
		*(float*)num = value;
	}

	public void Dispose()
	{
		try
		{
			_lib.MatDestroy(Ptr);
		}
		catch
		{
		}
	}
}
