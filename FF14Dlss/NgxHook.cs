using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// hook 游戏进程内实际加载的 NGX 实现，接管 DLSS 渲染比例。
/// 枚举所有模块，凡导出 NVSDK_NGX_D3D11_* 的全部 hook。
/// 对【每个】参数对象虚表都挂 SetI/GetUI（游戏会创建多个参数对象）。
/// 零 DLSSTweaks 依赖。
/// </summary>
public sealed class NgxHook : IDisposable
{
    public const string Build = "v1.5";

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

    // vftable 槽位（NGX 稳定 ABI）
    private const int VtableIndex_SetI = 3;
    private const int VtableIndex_GetUI = 12;

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private readonly nint ptrWidth = Marshal.StringToHGlobalAnsi("Width");
    private readonly nint ptrHeight = Marshal.StringToHGlobalAnsi("Height");

    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    private readonly HashSet<nint> hookedVtables = new(); // 每个虚表只 hook 一次
    private readonly HashSet<nint> seenParamObjects = new(); // 诊断：见过多少个参数对象

    private readonly object installLock = new();
    private bool coreScanned, disposed;
    private readonly List<string> scannedModules = new();

    // 诊断
    private int evalHits, allocHits, getUiHits, setIHits, overwritten;
    private int outWHits, outHHits, dynHits;
    private uint lastOutWOrig, lastOutWNew, lastFullW, lastFullH;
    private int lastRet;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> widthNames = new();

    public string Diagnostics =>
        $"[{Build}] Eval={evalHits} GetUI={getUiHits} SetI={setIHits} 参数对象={seenParamObjects.Count}\n" +
        $"OutW命中={outWHits} OutH命中={outHHits} 动态={dynHits} 已改写={overwritten}\n" +
        $"最后OutW {lastOutWOrig}->{lastOutWNew} ret={lastRet} Full={lastFullW}x{lastFullH}\n" +
        $"含Width参数: {string.Join(", ", System.Linq.Enumerable.Take(widthNames.Keys, 16))}\n" +
        $"模块: {string.Join(", ", scannedModules)}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => outWHits > 0 || hookedVtables.Count > 0;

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
                Status = $"[{Build}] 未发现 NGX 导出（进出游戏触发）";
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
            Status = $"[{Build}] 已挂钩 {hooks.Count} 入口，等待参数";
            log.Information($"[FF14Dlss {Build}] 模块: {string.Join(", ", scannedModules)}, hooks={hooks.Count}");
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
                Interlocked.Increment(ref allocHits);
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
            seenParamObjects.Add(parameters);
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;
                if (hookedVtables.Contains((nint)vtbl)) return; // 每个虚表只 hook 一次
                if (hookedVtables.Count > 0) return; // 只 hook 第一个虚表：NGX 所有参数对象共享同一 vftable，避免 original 串台
                var setIPtr = vtbl[VtableIndex_SetI];
                var getUiPtr = vtbl[VtableIndex_GetUI];
                if (setIPtr == nint.Zero || getUiPtr == nint.Zero) return;
                try
                {
                    ParameterSetIDelegate? setOrig = null;
                    ParameterSetIDelegate setD = (p, name, value) =>
                    {
                        Interlocked.Increment(ref setIHits);
                        var skey = ReadName(name);
                        if (config.Enabled && config.ForcePerfQuality &&
                            string.Equals(skey, "PerfQualityValue", StringComparison.OrdinalIgnoreCase))
                            value = config.Preset.ToNgxQuality();
                        setOrig!(p, name, value);
                    };
                    detours.Add(setD);
                    var setHook = interop.HookFromAddress<ParameterSetIDelegate>(setIPtr, setD);
                    setOrig = setHook.Original;
                    setHook.Enable();
                    hooks.Add(setHook);

                    var getHook = interop.HookFromAddress<ParameterGetUIDelegate>(getUiPtr, GetUIDetour);
                    GetUIOriginal = getHook.Original;
                    getHook.Enable();
                    hooks.Add(getHook);

                    hookedVtables.Add((nint)vtbl);
                    Status = $"[{Build}] 运行中：已接管 {hookedVtables.Count} 个参数虚表";
                    log.Information($"[FF14Dlss {Build}] 接管虚表 #{hookedVtables.Count}");
                }
                catch (Exception ex)
                {
                    log.Error(ex, "[FF14Dlss] hook 虚表失败");
                }
            }
        }
    }

    private int GetUIDetour(nint parameter, nint name, out uint outValue)
    {
        Interlocked.Increment(ref getUiHits);
        var key = ReadName(name) ?? "";

        // 诊断：记录所有含 Width 的参数名
        if (key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0)
            widthNames.TryAdd(key, 1);

        var ret = GetUIOriginal!(parameter, name, out outValue);

        bool isOutW = string.Equals(key, "OutWidth", StringComparison.OrdinalIgnoreCase);
        bool isOutH = string.Equals(key, "OutHeight", StringComparison.OrdinalIgnoreCase);
        bool isDyn = config.LockDynamicRange &&
            (key.IndexOf("Dynamic", StringComparison.OrdinalIgnoreCase) >= 0 &&
             (key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0 ||
              key.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0));

        if (isOutW) { Interlocked.Increment(ref outWHits); lastOutWOrig = outValue; lastRet = ret; }
        if (isOutH) Interlocked.Increment(ref outHHits);
        if (isDyn) Interlocked.Increment(ref dynHits);

        if (!config.Enabled) return ret;
        if (!isOutW && !isOutH && !isDyn) return ret;

        GetUIOriginal(parameter, ptrWidth, out var fullW);
        GetUIOriginal(parameter, ptrHeight, out var fullH);
        lastFullW = fullW; lastFullH = fullH;
        if (fullW == 0 || fullH == 0) return ret;

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint rw = (uint)Math.Round(fullW * pct / 100.0);
        uint rh = (uint)Math.Round(fullH * pct / 100.0);
        if (rw == 0 || rh == 0) return ret;

        var prev = outValue;
        if (isOutW) outValue = rw;
        else if (isOutH) outValue = rh;
        else // 动态
        {
            bool min = key.IndexOf(".Min.", StringComparison.OrdinalIgnoreCase) >= 0;
            if (key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0)
                outValue = min ? Math.Max(1u, rw - 1) : rw;
            else
                outValue = min ? Math.Max(1u, rh - 1) : rh;
        }
        if (outValue != prev) Interlocked.Increment(ref overwritten);
        if (isOutW) lastOutWNew = outValue;

        if (config.VerboseLog && isOutW)
            log.Debug($"[FF14Dlss] OutW {prev}->{outValue} Full={fullW}x{fullH} pct={pct} ret={ret}");
        return ret;
    }

    // 每个虚表的 GetUI Original 不同；用一个字段指向最近一次 hook 的 original。
    // 由于所有参数对象通常共享同一虚表，这里只有一个虚表，足够。
    private ParameterGetUIDelegate? GetUIOriginal;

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
