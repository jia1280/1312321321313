using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 复刻 DLSSTweaks 的“DLSSQualityLevels 全档位同比例”效果，方法更干净：
/// 只拦截 NVSDK_NGX_Parameter_SetI("PerfQualityValue")，把游戏 DRS 每次切换的档位
/// 固定成用户选择的那一档。
///
/// 为什么这样不会放大：
///   我们完全不动任何尺寸参数（OutWidth/OutHeight/Subrect.Dimensions），
///   纹理尺寸与 DLSS 认知始终由游戏自己保持一致。
///   游戏 DRS 无论想切到哪个档，DLSS 都按同一档位比例渲染，比例因此恒定。
///
/// NGX 档位枚举：0=MaxPerf(50%) 1=Balanced(58%) 2=MaxQuality(67%)
///               3=UltraPerformance(33%) 4=UltraQuality 5=DLAA(100%)
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn4";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NgxParamOut(nint outParams);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EvalDelegate(nint ctx, nint handle, nint parameters, nint cb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ParameterSetIDelegate(nint p, nint name, int val);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ParameterGetIDelegate(nint p, nint name, out int outVal);

    private const int VtableIndex_SetI = 3;
    private const int VtableIndex_GetI = 11;

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    private readonly HashSet<nint> hookedSetI = new();
    private readonly HashSet<nint> hookedGetI = new();
    private readonly object installLock = new();
    private bool scanned, disposed;

    private int setIHits, perfSetHits, forced;
    private int lastIn, lastOut;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> setNames = new();

    public string Diagnostics =>
        $"[NGX {Build}] SetI={setIHits} PerfQuality写入={perfSetHits} 已强制={forced}\n" +
        $"最近: PerfQualityValue {lastIn} -> {lastOut}  (目标档位 {TargetNgx()} = {TargetName()})\n" +
        $"SetI 参数采样: {string.Join(", ", System.Linq.Enumerable.Take(setNames.Keys, 10))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => perfSetHits > 0;

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
        this.interop = interop;
    }

    /// <summary>档位 → NGX PerfQualityValue。</summary>
    private int TargetNgx() => config.Preset switch
    {
        DlssPreset.Performance => 0,     // MaxPerf 50%
        DlssPreset.Balanced => 1,        // Balanced 58%
        DlssPreset.Quality => 2,         // MaxQuality 67%
        DlssPreset.UltraQuality => 2,    // 无标准档，取最高质量
        DlssPreset.DLAA => 5,            // DLAA 100%
        _ => PercentToNgx(config.CustomScalePercent),
    };

    private static int PercentToNgx(int pct) => pct switch
    {
        <= 40 => 3,   // UltraPerformance
        <= 54 => 0,   // MaxPerf
        <= 62 => 1,   // Balanced
        <= 72 => 2,   // MaxQuality
        _ => 2,
    };

    private string TargetName() => TargetNgx() switch
    {
        0 => "MaxPerf(50%)",
        1 => "Balanced(58%)",
        2 => "MaxQuality(67%)",
        3 => "UltraPerf(33%)",
        5 => "DLAA(100%)",
        _ => "?",
    };

    public void TryInstall()
    {
        if (disposed) return;
        lock (installLock)
        {
            if (!scanned)
            {
                scanned = true;
                try
                {
                    foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                    {
                        var h = m.BaseAddress;
                        if (GetProcAddress(h, "NVSDK_NGX_D3D11_EvaluateFeature") == 0 &&
                            GetProcAddress(h, "NVSDK_NGX_D3D11_GetParameters") == 0) continue;
                        HookEval(h);
                        HookOut(h, "NVSDK_NGX_D3D11_AllocateParameters");
                        HookOut(h, "NVSDK_NGX_D3D11_GetParameters");
                        HookOut(h, "NVSDK_NGX_D3D11_GetCapabilityParameters");
                    }
                    Status = $"[{Build}] 已挂钩，等待 PerfQuality";
                    log.Information($"[FF14Dlss {Build}] 档位锁定已装");
                }
                catch (Exception ex) { Status = $"安装失败: {ex.Message}"; log.Error(ex, "[FF14Dlss] 安装失败"); }
            }
        }
    }

    private void HookEval(nint mod)
    {
        var addr = GetProcAddress(mod, "NVSDK_NGX_D3D11_EvaluateFeature");
        if (addr == 0) return;
        try
        {
            EvalDelegate? orig = null;
            EvalDelegate d = (ctx, handle, parameters, cb) =>
            {
                if (parameters != 0) TryHookSetI(parameters);
                return orig!(ctx, handle, parameters, cb);
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<EvalDelegate>(addr, d);
            orig = hook.Original; hook.Enable(); hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] Eval hook 失败: {ex.Message}"); }
    }

    private void HookOut(nint mod, string export)
    {
        var addr = GetProcAddress(mod, export);
        if (addr == 0) return;
        try
        {
            NgxParamOut? orig = null;
            NgxParamOut d = (outParams) =>
            {
                var r = orig!(outParams);
                if (outParams != 0) { var p = Marshal.ReadIntPtr(outParams); if (p != 0) TryHookSetI(p); }
                return r;
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<NgxParamOut>(addr, d);
            orig = hook.Original; hook.Enable(); hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] {export} hook 失败: {ex.Message}"); }
    }

    private void TryHookSetI(nint parameters)
    {
        lock (installLock)
        {
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;

                var setI = vtbl[VtableIndex_SetI];
                if (setI != nint.Zero && !hookedSetI.Contains(setI))
                {
                    try
                    {
                        ParameterSetIDelegate? sOrig = null;
                        ParameterSetIDelegate sd = (nint p, nint name, int val) =>
                        {
                            Interlocked.Increment(ref setIHits);
                            var key = Marshal.PtrToStringAnsi(name) ?? "";
                            if (setIHits <= 4000 && !string.IsNullOrEmpty(key))
                                setNames.TryAdd(key, 1);

                            if (key.Equals("PerfQualityValue", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref perfSetHits);
                                lastIn = val;
                                if (config.Enabled)
                                {
                                    var t = TargetNgx();
                                    if (val != t) Interlocked.Increment(ref forced);
                                    val = t;
                                }
                                lastOut = val;
                            }
                            sOrig!(p, name, val);
                        };
                        detours.Add(sd);
                        var sHook = interop.HookFromAddress<ParameterSetIDelegate>(setI, sd);
                        sOrig = sHook.Original;
                        sHook.Enable();
                        hooks.Add(sHook);
                        hookedSetI.Add(setI);
                        Status = $"[{Build}] 运行中：已锁 PerfQualityValue -> {TargetName()}";
                        log.Information($"[FF14Dlss {Build}] SetI(PerfQualityValue) 已接管");
                    }
                    catch (Exception ex) { log.Debug($"[FF14Dlss] SetI hook 失败: {ex.Message}"); }
                }

                // GetI 只用于诊断，确认游戏是否读回 PerfQualityValue
                var getI = vtbl[VtableIndex_GetI];
                if (getI != nint.Zero && !hookedGetI.Contains(getI))
                {
                    try
                    {
                        ParameterGetIDelegate? gOrig = null;
                        ParameterGetIDelegate gd = (nint p, nint name, out int outVal) =>
                        {
                            var ret = gOrig!(p, name, out outVal);
                            return ret;
                        };
                        detours.Add(gd);
                        var gHook = interop.HookFromAddress<ParameterGetIDelegate>(getI, gd);
                        gOrig = gHook.Original;
                        gHook.Enable();
                        hooks.Add(gHook);
                        hookedGetI.Add(getI);
                    }
                    catch { }
                }
            }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var h in hooks) { try { h.Dispose(); } catch { } }
        hooks.Clear();
        Status = "已卸载";
    }
}