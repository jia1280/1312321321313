using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 直接 hook 游戏进程内【实际加载】的 NGX 核心 DLL，接管 DLSS 渲染比例。
/// 不猜模块名、不猜路径：枚举进程所有模块，找到导出 NVSDK_NGX_D3D11_* 的那个就是核心，
/// 无论你用什么工具把 DLL 映射/替换到哪、改成什么文件名都能 hook 到。
///
/// 拿到 NGX 参数对象后 hook 其虚表：
///   SetI (idx3)  -> 强制 PerfQualityValue
///   GetUI(idx12) -> OutWidth/OutHeight + 动态 min/max 按档位比例重算
/// 零 DLSSTweaks 依赖，跨 DLSS 版本通用。
/// </summary>
public sealed class NgxHook : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    // NGX x64 签名（cdecl）
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NgxParamOutDelegate(nint outParameters);           // Allocate/Get/GetCapability
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EvaluateFeatureDelegate(nint ctx, nint handle, nint parameters, nint callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ParameterGetUIDelegate(nint parameter, nint name, out uint outValue);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ParameterSetIDelegate(nint parameter, nint name, int value);

    // NVSDK_NGX_Parameter vftable 槽位（NGX SDK 稳定 ABI）
    private const int VtableIndex_SetI = 3;   // 0x18
    private const int VtableIndex_GetUI = 12; // 0x60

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

    // delegate 保活
    private readonly NgxParamOutDelegate allocDetour, getParamsDetour, getCapDetour;
    private readonly EvaluateFeatureDelegate evalDetour;
    private readonly ParameterGetUIDelegate getUiDetour;
    private readonly ParameterSetIDelegate setIDetour;

    private Hook<NgxParamOutDelegate>? allocHook, getParamsHook, getCapHook;
    private Hook<EvaluateFeatureDelegate>? evalHook;
    private Hook<ParameterGetUIDelegate>? getUiHook;
    private Hook<ParameterSetIDelegate>? setIHook;

    private readonly object installLock = new();
    private bool coreHooked, paramHooked, disposed;
    private string coreModule = "";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => paramHooked;

    public NgxHook(Configuration config, IPluginLog log, IGameInteropProvider interop)
    {
        this.config = config;
        this.log = log;
        this.interop = interop;
        allocDetour = AllocDetour;
        getParamsDetour = GetParamsDetour;
        getCapDetour = GetCapDetour;
        evalDetour = EvalDetour;
        getUiDetour = GetUIDetour;
        setIDetour = SetIDetour;
    }

    /// <summary>每帧调用：扫描进程模块，找到 NGX 核心并安装 hook。</summary>
    public void TryInstall()
    {
        if (disposed || coreHooked) return;
        lock (installLock)
        {
            if (coreHooked) return;
            nint alloc = 0, getp = 0, getcap = 0, eval = 0;
            string found = "";
            try
            {
                foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                {
                    var h = m.BaseAddress;
                    var a = GetProcAddress(h, "NVSDK_NGX_D3D11_AllocateParameters");
                    var g = GetProcAddress(h, "NVSDK_NGX_D3D11_GetParameters");
                    var c = GetProcAddress(h, "NVSDK_NGX_D3D11_GetCapabilityParameters");
                    var e = GetProcAddress(h, "NVSDK_NGX_D3D11_EvaluateFeature");
                    if (a != 0 || g != 0 || c != 0 || e != 0)
                    {
                        alloc = a; getp = g; getcap = c; eval = e;
                        found = $"{m.ModuleName} @ {m.FileName}";
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Status = $"扫描模块失败: {ex.Message}";
                return;
            }

            if (alloc == 0 && getp == 0 && getcap == 0 && eval == 0)
            {
                Status = "等待 NGX 核心 DLL 加载（进出一次游戏触发）";
                return;
            }

            try
            {
                // EvaluateFeature 每帧调用，第三个参数直接就是 NGX 参数对象 —— 最可靠的拿取点。
                if (eval != 0)
                {
                    evalHook = interop.HookFromAddress<EvaluateFeatureDelegate>(eval, evalDetour);
                    evalHook.Enable();
                }
                if (alloc != 0)
                {
                    allocHook = interop.HookFromAddress<NgxParamOutDelegate>(alloc, allocDetour);
                    allocHook.Enable();
                }
                if (getp != 0)
                {
                    getParamsHook = interop.HookFromAddress<NgxParamOutDelegate>(getp, getParamsDetour);
                    getParamsHook.Enable();
                }
                if (getcap != 0)
                {
                    getCapHook = interop.HookFromAddress<NgxParamOutDelegate>(getcap, getCapDetour);
                    getCapHook.Enable();
                }
                coreHooked = true;
                coreModule = found;
                Status = $"已挂钩 NGX 核心，等待参数对象：{found}";
                log.Information($"[FF14Dlss] NGX hook 已安装: {found}");
            }
            catch (Exception ex)
            {
                Status = $"hook 失败: {ex.Message}";
                log.Error(ex, "[FF14Dlss] 安装 NGX hook 失败");
            }
        }
    }

    private int EvalDetour(nint ctx, nint handle, nint parameters, nint callback)
    {
        if (!paramHooked) TryHookParameters(parameters);
        return evalHook!.Original(ctx, handle, parameters, callback);
    }
    private int AllocDetour(nint outParams)
    {
        var r = allocHook!.Original(outParams);
        if (outParams != 0) TryHookParameters(Marshal.ReadIntPtr(outParams));
        return r;
    }
    private int GetParamsDetour(nint outParams)
    {
        var r = getParamsHook!.Original(outParams);
        if (outParams != 0) TryHookParameters(Marshal.ReadIntPtr(outParams));
        return r;
    }
    private int GetCapDetour(nint outParams)
    {
        var r = getCapHook!.Original(outParams);
        if (outParams != 0) TryHookParameters(Marshal.ReadIntPtr(outParams));
        return r;
    }

    private void TryHookParameters(nint parameters)
    {
        lock (installLock)
        {
            if (paramHooked || parameters == nint.Zero) return;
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
                    Status = $"运行中：档位与动态范围已接管（核心 {coreModule}）";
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
        if (!config.Enabled || ret != 1) return ret; // NVSDK_NGX_Result_Success = 1

        var isOutW = NameEquals(name, Name_OutWidth);
        var isOutH = NameEquals(name, Name_OutHeight);
        var isMaxW = NameEquals(name, Name_DynMaxW);
        var isMaxH = NameEquals(name, Name_DynMaxH);
        var isMinW = NameEquals(name, Name_DynMinW);
        var isMinH = NameEquals(name, Name_DynMinH);
        if (!isOutW && !isOutH &&
            !(config.LockDynamicRange && (isMaxW || isMaxH || isMinW || isMinH)))
            return ret;

        var original = getUiHook!.Original;
        original(parameter, Marshal.UnsafeAddrOfPinnedArrayElement(Name_Width, 0), out var fullW);
        original(parameter, Marshal.UnsafeAddrOfPinnedArrayElement(Name_Height, 0), out var fullH);
        if (fullW == 0 || fullH == 0) return ret;

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint rw = (uint)Math.Round(fullW * pct / 100.0);
        uint rh = (uint)Math.Round(fullH * pct / 100.0);
        if (rw == 0 || rh == 0) return ret;

        if (isOutW) outValue = rw;
        else if (isOutH) outValue = rh;
        else if (config.LockDynamicRange)
        {
            // 动态范围锁定：max 固定到档位值，min 留 1px 差防止游戏因 min==max 关闭 DLSS。
            if (isMaxW) outValue = rw;
            else if (isMaxH) outValue = rh;
            else if (isMinW) outValue = Math.Max(1u, rw - 1);
            else if (isMinH) outValue = Math.Max(1u, rh - 1);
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
            for (int i = 0; i < asciiWithNull.Length; i++)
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
        evalHook?.Disable(); evalHook?.Dispose();
        allocHook?.Disable(); allocHook?.Dispose();
        getParamsHook?.Disable(); getParamsHook?.Dispose();
        getCapHook?.Disable(); getCapHook?.Dispose();
        Status = "已卸载";
    }
}
