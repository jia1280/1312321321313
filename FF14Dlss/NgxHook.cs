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
    public const string Build = "v1.7";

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

    public string Diagnostics =>
        $"[{Build}] Eval={evalHits} GetUI={getUiHits} SetUI={setUiHits} SetI={setIHits}\n" +
        $"渲染W命中={renderWHits} 渲染H命中={renderHHits} BatchedW={batchedWHits} OutW={outWHits} 已改写={overwritten}\n" +
        $"全分辨率={fullW}x{fullH} GetUI渲染W {lastRenderWOrig}->{lastRenderWNew} SetUI的OutW={setOutWNew}\n" +
        $"读Width参数: {string.Join(", ", System.Linq.Enumerable.Take(widthNames.Keys, 12))}\n" +
        $"写Width参数: {string.Join(", ", System.Linq.Enumerable.Take(setUiNames.Keys, 12))}";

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

                            // 在源头改写游戏写入的 OutWidth/OutHeight —— 这是 DLSS 真正用的渲染目标尺寸
                            if (config.Enabled)
                            {
                                uint fw = fullW, fh = fullH;
                                var pct = config.Preset.ScalePercent(config.CustomScalePercent);
                                bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase);
                                bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase);
                                if (isOutW && fw > 0) { value = (uint)Math.Round(fw * pct / 100.0); Interlocked.Increment(ref overwritten); setOutWNew = value; }
                                else if (isOutH && fh > 0) { value = (uint)Math.Round(fh * pct / 100.0); Interlocked.Increment(ref overwritten); }
                            }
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
        if (key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0)
            widthNames.TryAdd(key, 1);

        var ret = GetUIOriginal!(parameter, name, out outValue);

        // 目标：新版 subrect 渲染尺寸（主），batched tile（次），老式 OutWidth（兼容）
        bool isRenderW = key.Equals("DLSS.Render.Subrect.Dimensions.Width", StringComparison.OrdinalIgnoreCase);
        bool isRenderH = key.Equals("DLSS.Render.Subrect.Dimensions.Height", StringComparison.OrdinalIgnoreCase);
        bool isBatchedW = key.Equals("DLSS.BatchedTile.Input.Width", StringComparison.OrdinalIgnoreCase);
        bool isBatchedH = key.Equals("DLSS.BatchedTile.Input.Height", StringComparison.OrdinalIgnoreCase);
        bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase);
        bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase);
        bool isDyn = config.LockDynamicRange &&
            key.IndexOf("Dynamic", StringComparison.OrdinalIgnoreCase) >= 0 &&
            (key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0 ||
             key.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0);

        if (isRenderW) { Interlocked.Increment(ref renderWHits); lastRenderWOrig = outValue; lastRet = ret; }
        if (isRenderH) Interlocked.Increment(ref renderHHits);
        if (isBatchedW || isBatchedH) Interlocked.Increment(ref batchedWHits);
        if (isOutW) outWHits++;
        if (isDyn) dynHits++;

        if (!config.Enabled) return ret;
        if (!isRenderW && !isRenderH && !isOutW && !isOutH && !isDyn) return ret;

        // 全分辨率：优先用 SetUI 捕获的；没有则从 NGX 的 Width/Height 读
        uint fw = fullW, fh = fullH;
        if (fw == 0 || fh == 0)
        {
            GetUIOriginal(parameter, ptrWidth, out var rw0);
            GetUIOriginal(parameter, ptrHeight, out var rh0);
            if (fw == 0) fw = rw0;
            if (fh == 0) fh = rh0;
        }
        lastFullW = fw; lastFullH = fh;
        if (fw == 0 || fh == 0) return ret;

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint tw = (uint)Math.Round(fw * pct / 100.0);
        uint th = (uint)Math.Round(fh * pct / 100.0);
        if (tw == 0 || th == 0) return ret;

        var prev = outValue;
        bool keyIsWidth = key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0;
        if (isRenderW || isBatchedW || isOutW) outValue = tw;
        else if (isRenderH || isBatchedH || isOutH) outValue = th;
        else if (isDyn)
        {
            bool min = key.IndexOf(".Min.", StringComparison.OrdinalIgnoreCase) >= 0;
            outValue = keyIsWidth
                ? (min ? Math.Max(1u, tw - 1) : tw)
                : (min ? Math.Max(1u, th - 1) : th);
        }
        if (outValue != prev) Interlocked.Increment(ref overwritten);
        if (isRenderW) lastRenderWNew = outValue;

        if (config.VerboseLog && (isRenderW || isOutW))
            log.Debug($"[FF14Dlss] {key} {prev}->{outValue} full={fw}x{fh} pct={pct}");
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
