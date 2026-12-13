using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// hook 游戏进程内实际加载的 NGX 实现，接管 DLSS 渲染比例。
/// 新版 DLSS(3.7+/4) 用 subrect 参数体系：
///   全分辨率：游戏 SetUI("Width"/"Height") 写入
///   渲染分辨率：游戏 GetUI("DLSS.Render.Subrect.Dimensions.Width"/".Height") 读取
/// 我们捕获写入的全分辨率，改写读取的渲染尺寸 = 全分辨率 * 档位比例。
/// 零 DLSSTweaks 依赖。
/// </summary>
public sealed class NgxHook : IDisposable
{
    public const string Build = "v1.9";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NgxParamOutDelegate(nint outParameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EvaluateFeatureDelegate(nint ctx, nint handle, nint parameters, nint callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ParameterGetUIDelegate(nint parameter, nint name, out uint outValue);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ParameterSetIDelegate(nint parameter, nint name, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ParameterSetUIDelegate(nint parameter, nint name, uint value);

    // vftable 槽位（NGX 稳定 ABI）
    private const int VtableIndex_SetI = 3;
    private const int VtableIndex_SetUI = 4;
    private const int VtableIndex_GetUI = 12;

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private readonly nint ptrWidth = Marshal.StringToHGlobalAnsi("Width");
    private readonly nint ptrHeight = Marshal.StringToHGlobalAnsi("Height");

    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    private readonly object installLock = new();
    private bool coreScanned, disposed;
    private readonly List<string> scannedModules = new();

    // 捕获的全分辨率（游戏 SetUI 写入）
    private uint fullW, fullH;

    // GetUI 原始委托（只有一个虚表）
    private ParameterGetUIDelegate? GetUIOriginal;

    // 诊断
    private int evalHits, getUiHits, setUiHits, setIHits, overwritten;
    private int renderWHits, renderHHits, batchedWHits, outWHits, dynHits;
    private uint lastRenderWOrig, lastRenderWNew, lastFullW, lastFullH, setOutWNew;
    private int lastRet;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> widthNames = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> setUiNames = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> allQueriedNames = new();

    public string Diagnostics =>
        $"[{Build}] Eval={evalHits} GetUI={getUiHits} SetUI={setUiHits} SetI={setIHits}\n" +
        $"渲染W命中={renderWHits} 渲染H命中={renderHHits} BatchedW={batchedWHits} OutW={outWHits} 已改写={overwritten}\n" +
        $"实时全分辨率(GetUI Width)={lastFullW}x{lastFullH} 缓存全分辨率={fullW}x{fullH}\n" +
        $"改写 {lastRenderWOrig}->{lastRenderWNew} ret={lastRet}\n" +
        $"查询参数: {string.Join(", ", System.Linq.Enumerable.Take(allQueriedNames.Keys, 20))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => renderWHits > 0 || outWHits > 0;

    public NgxHook(Configuration config, IPluginLog log, IGameInteropProvider interop)
    {
        this.config = config;
        this.log = log;
        this.interop = interop;
    }

    public void TryInstall()
    {
        if (disposed) return;
        lock (installLock)
        {
            if (!coreScanned)
            {
                coreScanned = true;
                ScanAndHook();
            }
        }
    }

    private void ScanAndHook()
    {
        try
        {
            var candidates = new List<(nint h, string name)>();
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
            {
                var h = m.BaseAddress;
                if (GetProcAddress(h, "NVSDK_NGX_D3D11_EvaluateFeature") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_AllocateParameters") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_GetParameters") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_GetCapabilityParameters") != 0)
                    candidates.Add((h, m.ModuleName));
            }
            if (candidates.Count == 0)
            {
                Status = $"[{Build}] 未发现 NGX 导出";
                return;
            }
            foreach (var (h, name) in candidates)
            {
                scannedModules.Add(name);
                HookEvalExport(h);
                HookParamExport(h, "NVSDK_NGX_D3D11_AllocateParameters");
                HookParamExport(h, "NVSDK_NGX_D3D11_GetParameters");
                HookParamExport(h, "NVSDK_NGX_D3D11_GetCapabilityParameters");
            }
            Status = $"[{Build}] 已挂钩，等待参数对象";
            log.Information($"[FF14Dlss {Build}] 模块: {string.Join(", ", scannedModules)}");
        }
        catch (Exception ex)
        {
            Status = $"[{Build}] 扫描失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] 扫描失败");
        }
    }

    private void HookEvalExport(nint mod)
    {
        var addr = GetProcAddress(mod, "NVSDK_NGX_D3D11_EvaluateFeature");
        if (addr == 0) return;
        try
        {
            EvaluateFeatureDelegate? original = null;
            EvaluateFeatureDelegate d = (ctx, handle, parameters, callback) =>
            {
                Interlocked.Increment(ref evalHits);
                if (parameters != 0) TryHookParameters(parameters);
                return original!(ctx, handle, parameters, callback);
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<EvaluateFeatureDelegate>(addr, d);
            original = hook.Original;
            hook.Enable();
            hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] Eval hook 失败: {ex.Message}"); }
    }

    private void HookParamExport(nint mod, string export)
    {
        var addr = GetProcAddress(mod, export);
        if (addr == 0) return;
        try
        {
            NgxParamOutDelegate? original = null;
            NgxParamOutDelegate d = (outParams) =>
            {
                var r = original!(outParams);
                if (outParams != 0)
                {
                    var p = Marshal.ReadIntPtr(outParams);
                    if (p != 0) TryHookParameters(p);
                }
                return r;
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<NgxParamOutDelegate>(addr, d);
            original = hook.Original;
            hook.Enable();
            hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] {export} hook 失败: {ex.Message}"); }
    }

    private void TryHookParameters(nint parameters)
    {
        lock (installLock)
        {
            if (parameters == nint.Zero) return;
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;
                if (GetUIOriginal != null) return; // 已 hook
                var setIPtr = vtbl[VtableIndex_SetI];
                var setUiPtr = vtbl[VtableIndex_SetUI];
                var getUiPtr = vtbl[VtableIndex_GetUI];
                if (setIPtr == nint.Zero || getUiPtr == nint.Zero) return;
                try
                {
                    // SetI: PerfQualityValue
                    ParameterSetIDelegate? setOrig = null;
                    ParameterSetIDelegate setD = (p, name, value) =>
                    {
                        var skey = ReadName(name) ?? "";
                        if (config.Enabled && config.ForcePerfQuality &&
                            skey.Equals("PerfQualityValue", StringComparison.OrdinalIgnoreCase))
                            value = config.Preset.ToNgxQuality();
                        setOrig!(p, name, value);
                    };
                    detours.Add(setD);
                    var setHook = interop.HookFromAddress<ParameterSetIDelegate>(setIPtr, setD);
                    setOrig = setHook.Original;
                    setHook.Enable();
                    hooks.Add(setHook);

                    // SetUI: 捕获全分辨率 Width/Height
                    if (setUiPtr != nint.Zero)
                    {
                        ParameterSetUIDelegate? setUIOrig = null;
                        ParameterSetUIDelegate setUID = (p, name, value) =>
                        {
                            Interlocked.Increment(ref setUiHits);
                            var key = ReadName(name) ?? "";
                            bool isWidthKey = key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0;
                            bool isHeightKey = key.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (isWidthKey || isHeightKey)
                                setUiNames.TryAdd($"{key}={value}", 1);

                            // 全分辨率：取最大值锁定，防止被渲染分辨率(1485/835)覆盖基准
                            if (key.Equals("Width", StringComparison.OrdinalIgnoreCase) && value > fullW)
                                Interlocked.Exchange(ref fullW, value);
                            else if (key.Equals("Height", StringComparison.OrdinalIgnoreCase) && value > fullH)
                                Interlocked.Exchange(ref fullH, value);

                            // v1.8: 不再改写 SetUI 写入值 —— 那会导致渲染纹理尺寸与 DLSS 读取区域不匹配，
                            // 表现为“左上角被放大/闪烁”。只在 GetUI 读取端改写（DLSSTweaks 验证过的路子）。
                            setUIOrig!(p, name, value);
                        };
                        detours.Add(setUID);
                        var setUIHook = interop.HookFromAddress<ParameterSetUIDelegate>(setUiPtr, setUID);
                        setUIOrig = setUIHook.Original;
                        setUIHook.Enable();
                        hooks.Add(setUIHook);
                    }

                    // GetUI: 改写渲染分辨率
                    var getHook = interop.HookFromAddress<ParameterGetUIDelegate>(getUiPtr, GetUIDetour);
                    GetUIOriginal = getHook.Original;
                    getHook.Enable();
                    hooks.Add(getHook);

                    Status = $"[{Build}] 运行中：已接管 NGX 参数虚表";
                    log.Information($"[FF14Dlss {Build}] 参数虚表已接管");
                }
                catch (Exception ex)
                {
                    Status = $"[{Build}] hook 虚表失败: {ex.Message}";
                    log.Error(ex, "[FF14Dlss] hook 虚表失败");
                }
            }
        }
    }

    private int GetUIDetour(nint parameter, nint name, out uint outValue)
    {
        Interlocked.Increment(ref getUiHits);
        var key = ReadName(name) ?? "";

        // 诊断：记录所有被查询的参数名（前若干次），看这游戏到底向 NGX 要什么
        if (getUiHits <= 3000 && !string.IsNullOrEmpty(key))
            allQueriedNames.TryAdd($"{key}={0}", 1);

        var ret = GetUIOriginal!(parameter, name, out outValue);
        if (ret != 1) return ret; // NVSDK_NGX_Result_Success

        // ===== 逐行复刻 DLSSTweaks 的 GetUI 逻辑 =====
        // isDynamicRes: 名字以 "DLSS.Get.Dynamic" 开头
        bool isDynamic = key.StartsWith("DLSS.Get.Dynamic", StringComparison.OrdinalIgnoreCase);
        const string dynW = "DLSS.Get.Dynamic.Max.Render.Width";
        const string dynH = "DLSS.Get.Dynamic.Max.Render.Height";
        const string dynMinW = "DLSS.Get.Dynamic.Min.Render.Width";
        const string dynMinH = "DLSS.Get.Dynamic.Min.Render.Height";

        // isOutWidth = "OutWidth" 或 (动态 && max/min width)
        bool isOutWidth = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase) ||
            (config.LockDynamicRange && isDynamic &&
             (key.Equals(dynW, StringComparison.OrdinalIgnoreCase) ||
              key.Equals(dynMinW, StringComparison.OrdinalIgnoreCase)));
        bool isOutHeight = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase) ||
            (config.LockDynamicRange && isDynamic &&
             (key.Equals(dynH, StringComparison.OrdinalIgnoreCase) ||
              key.Equals(dynMinH, StringComparison.OrdinalIgnoreCase)));

        if (key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase)) outWHits++;
        if (isDynamic && isOutWidth) dynHits++;
        if (!config.Enabled) return ret;
        if (!isOutWidth && !isOutHeight) return ret;

        var prev = outValue;
        // 关键：全分辨率实时从 NGX 的 Width/Height 读（DLSSTweaks 原样）
        GetUIOriginal(parameter, ptrWidth, out var targetW);
        GetUIOriginal(parameter, ptrHeight, out var targetH);
        lastFullW = targetW; lastFullH = targetH;
        if (targetW == 0 || targetH == 0) return ret;

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint renderW = (uint)Math.Round(targetW * pct / 100.0);
        uint renderH = (uint)Math.Round(targetH * pct / 100.0);

        if (isOutWidth) outValue = renderW;
        else if (isOutHeight) outValue = renderH;

        // 动态最小值留 -1 偏移（DLSSTweaks dynamicResolutionMinOffset=-1）
        if (isDynamic)
        {
            bool isMin = key.Equals(dynMinW, StringComparison.OrdinalIgnoreCase) ||
                         key.Equals(dynMinH, StringComparison.OrdinalIgnoreCase);
            if (isMin && outValue > 0)
                outValue -= 1;
        }

        if (outValue != prev) Interlocked.Increment(ref overwritten);
        lastRenderWOrig = prev; lastRenderWNew = outValue; lastRet = ret;

        if (config.VerboseLog)
            log.Debug($"[FF14Dlss] {key} {prev}->{outValue} full={targetW}x{targetH} pct={pct}");
        return ret;
    }

    private static string? ReadName(nint name)
    {
        if (name == nint.Zero) return null;
        try { return Marshal.PtrToStringAnsi(name); } catch { return null; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var h in hooks) { try { h.Dispose(); } catch { } }
        hooks.Clear();
        try { Marshal.FreeHGlobal(ptrWidth); Marshal.FreeHGlobal(ptrHeight); } catch { }
        Status = "已卸载";
    }
}
