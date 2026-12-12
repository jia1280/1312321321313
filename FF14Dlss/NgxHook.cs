using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 直接 hook NVIDIA NGX 的标准 ABI，在进程内接管 DLSS 渲染比例。
/// 不依赖任何 DLSSTweaks 文件，也不绑定特定版本的 nvngx_dlss.dll：
/// hook 的 EvaluateFeature 是 NGX SDK 稳定导出，3.5.10 / 新模型 DLSS 均有此导出。
///
/// 原理（与 DLSSTweaks 一致，独立实现）：
///   1. hook NVSDK_NGX_D3D11_EvaluateFeature，拿到 NGX 参数对象指针。
///   2. 参数对象首指针指向虚表，hook 虚表里的 SetI(idx3) 与 GetUI(idx12)。
///   3. SetI("PerfQualityValue") -> 强制改成所选档位。
///   4. GetUI("OutWidth"/"OutHeight"/动态 min-max) -> 用所选比例按全分辨率重算。
/// </summary>
public sealed class NgxHook : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetModuleHandleA(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    // ---- NGX 调用的原生签名（x64 下 cdecl/stdcall 一致）----
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint EvaluateFeatureDelegate(nint devCtx, nint featureHandle, nint parameters, nint callback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ParameterGetUIDelegate(nint parameter, nint name, out uint outValue);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ParameterSetIDelegate(nint parameter, nint name, int value);

    // 虚表槽位：与 NGX SDK 的 NVSDK_NGX_Parameter 接口顺序一致（稳定 ABI）。
    private const int VtableIndex_SetI = 3;   // 0x18
    private const int VtableIndex_GetUI = 12; // 0x60

    // NGX 参数名（ANSI）
    private static readonly byte[] Name_OutWidth = Encoding.ASCII.GetBytes("OutWidth\0");
    private static readonly byte[] Name_OutHeight = Encoding.ASCII.GetBytes("OutHeight\0");
    private static readonly byte[] Name_Width = Encoding.ASCII.GetBytes("Width\0");
    private static readonly byte[] Name_Height = Encoding.ASCII.GetBytes("Height\0");
    private static readonly byte[] Name_PerfQuality = Encoding.ASCII.GetBytes("PerfQualityValue\0");
    private static readonly byte[] Name_DynMaxW = Encoding.ASCII.GetBytes("DLSS.Get.Dynamic.Max.Render.Width\0");
    private static readonly byte[] Name_DynMaxH = Encoding.ASCII.GetBytes("DLSS.Get.Dynamic.Max.Render.Height\0");
    private static readonly byte[] Name_DynMinW = Encoding.ASCII.GetBytes("DLSS.Get.Dynamic.Min.Render.Width\0");
    private static readonly byte[] Name_DynMinH = Encoding.ASCII.GetBytes("DLSS.Get.Dynamic.Min.Render.Height\0");

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    // delegate 字段必须保活，否则 GC 回收后 hook 回调会崩溃。
    private readonly EvaluateFeatureDelegate evaluateDetour;
    private readonly ParameterGetUIDelegate getUiDetour;
    private readonly ParameterSetIDelegate setIDetour;

    private Hook<EvaluateFeatureDelegate>? evaluateHook;
    private Hook<ParameterGetUIDelegate>? getUiHook;
    private Hook<ParameterSetIDelegate>? setIHook;

    private readonly object installLock = new();
    private bool paramHooked;
    private bool disposed;

    public string Status { get; private set; } = "未安装";
    public bool IsActive => evaluateHook?.IsEnabled == true;

    public NgxHook(Configuration config, IPluginLog log, IGameInteropProvider interop)
    {
        this.config = config;
        this.log = log;
        this.interop = interop;
        evaluateDetour = EvaluateDetour;
        getUiDetour = GetUIDetour;
        setIDetour = SetIDetour;
    }

    /// <summary>由 Framework.Update 反复调用，直到 DLSS 模块加载后安装 hook。</summary>
    public void TryInstall()
    {
        if (disposed || evaluateHook != null) return;
        lock (installLock)
        {
            if (evaluateHook != null) return;
            // FF14 DX11 走 D3D11 的 NGX 接口。该 DLL 未加载时地址为 0，等下一帧再试。
            var ngx = GetModuleHandleA("nvngx_dlss.dll");
            if (ngx == nint.Zero)
            {
                Status = "等待 nvngx_dlss.dll 加载";
                return;
            }
            var addr = GetProcAddress(ngx, "NVSDK_NGX_D3D11_EvaluateFeature");
            if (addr == nint.Zero)
            {
                Status = "未找到 D3D11_EvaluateFeature 导出";
                return;
            }
            try
            {
                evaluateHook = interop.HookFromAddress<EvaluateFeatureDelegate>(addr, evaluateDetour);
                evaluateHook.Enable();
                Status = "已挂钩 D3D11_EvaluateFeature，等待参数对象";
                log.Information($"[FF14Dlss] NGX hook 已安装: {Status}");
            }
            catch (Exception ex)
            {
                Status = $"hook 失败: {ex.Message}";
                log.Error(ex, "[FF14Dlss] 安装 EvaluateFeature hook 失败");
            }
        }
    }

    private nint EvaluateDetour(nint devCtx, nint featureHandle, nint parameters, nint callback)
    {
        if (!paramHooked && parameters != nint.Zero)
            TryHookParameters(parameters);
        return evaluateHook!.Original(devCtx, featureHandle, parameters, callback);
    }

    private void TryHookParameters(nint parameters)
    {
        lock (installLock)
        {
            if (paramHooked) return;
            try
            {
                unsafe
                {
                    var vtbl = *(nint**)parameters;
                    if (vtbl == null) return;

                    var setIPtr = vtbl[VtableIndex_SetI];
                    var getUiPtr = vtbl[VtableIndex_GetUI];
                    if (setIPtr == nint.Zero || getUiPtr == nint.Zero) return;

                    setIHook = interop.HookFromAddress<ParameterSetIDelegate>(setIPtr, setIDetour);
                    getUiHook = interop.HookFromAddress<ParameterGetUIDelegate>(getUiPtr, getUiDetour);
                    setIHook.Enable();
                    getUiHook.Enable();
                    paramHooked = true;
                    Status = "运行中：档位与动态范围已接管";
                    log.Information("[FF14Dlss] NGX 参数虚表已接管");
                }
            }
            catch (Exception ex)
            {
                Status = $"参数 hook 失败: {ex.Message}";
                log.Error(ex, "[FF14Dlss] hook NGX 参数虚表失败");
            }
        }
    }

    private void SetIDetour(nint parameter, nint name, int value)
    {
        if (config.Enabled && config.ForcePerfQuality && NameEquals(name, Name_PerfQuality))
            value = config.Preset.ToNgxQuality();
        setIHook!.Original(parameter, name, value);
    }

    private int GetUIDetour(nint parameter, nint name, out uint outValue)
    {
        var ret = getUiHook!.Original(parameter, name, out outValue);
        if (!config.Enabled || ret != 1) // NVSDK_NGX_Result_Success = 1
            return ret;

        var isOutW = NameEquals(name, Name_OutWidth);
        var isOutH = NameEquals(name, Name_OutHeight);
        var isDyn = config.LockDynamicRange &&
                    (NameEquals(name, Name_DynMaxW) || NameEquals(name, Name_DynMaxH) ||
                     NameEquals(name, Name_DynMinW) || NameEquals(name, Name_DynMinH));

        if (!isOutW && !isOutH && !isDyn)
            return ret;

        // 读取全分辨率 Width/Height（用 hook 框架提供的原始委托，避免每帧重复 Marshal）
        var original = getUiHook!.Original;
        original(parameter, Marshal.UnsafeAddrOfPinnedArrayElement(Name_Width, 0), out var fullW);
        original(parameter, Marshal.UnsafeAddrOfPinnedArrayElement(Name_Height, 0), out var fullH);

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint ratioW = (uint)Math.Round(fullW * pct / 100.0);
        uint ratioH = (uint)Math.Round(fullH * pct / 100.0);
        if (ratioW == 0 || ratioH == 0) return ret;

        if (isOutW) outValue = ratioW;
        else if (isOutH) outValue = ratioH;
        else if (isDyn)
        {
            // 动态范围：max 固定到档位比例；min 留 1px 差值，避免部分游戏因 min==max 强制关闭 DLSS。
            if (NameEquals(name, Name_DynMaxW)) outValue = ratioW;
            else if (NameEquals(name, Name_DynMaxH)) outValue = ratioH;
            else if (NameEquals(name, Name_DynMinW)) outValue = Math.Max(1u, ratioW - 1);
            else if (NameEquals(name, Name_DynMinH)) outValue = Math.Max(1u, ratioH - 1);
        }

        if (config.VerboseLog)
            log.Debug($"[FF14Dlss] GetUI {Marshal.PtrToStringAnsi(name)}={outValue} (full {fullW}x{fullH}, {pct}%)");
        return ret;
    }

    private static unsafe bool NameEquals(nint ptr, byte[] asciiWithNull)
    {
        if (ptr == nint.Zero) return false;
        fixed (byte* p = asciiWithNull)
        {
            var a = (byte*)ptr;
            int i = 0;
            for (; i < asciiWithNull.Length; i++)
                if (a[i] != p[i]) return false;
            return true;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        getUiHook?.Disable(); getUiHook?.Dispose();
        setIHook?.Disable(); setIHook?.Dispose();
        evaluateHook?.Disable(); evaluateHook?.Dispose();
        Status = "已卸载";
    }
}
