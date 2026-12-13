using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 逐行复刻 DLSSTweaks：hook NGX 参数【函数地址】(不是只 hook 第一个虚表)，覆盖所有共享该函数的参数对象。
/// 关键：DLSSTweaks 用 create_inline hook 虚表里的函数地址，所有用同一函数的对象都被 hook，
/// 因此它能从 capability 对象读到 Width=2560。我之前按虚表指针去重只 hook 了 1 个对象(读不到 Width)。
/// 全分辨率从任一对象读到 Width/Height>0 时缓存；GetUI 改 OutWidth/OutHeight + 动态范围(按档位比例)。
/// 零 DLSSTweaks 文件依赖。
/// </summary>
public sealed class NgxHook : IDisposable
{
    public const string Build = "v2.3";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NgxParamOutDelegate(nint outParameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EvaluateFeatureDelegate(nint ctx, nint handle, nint parameters, nint callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ParameterGetUIDelegate(nint p, nint name, out uint outValue);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ParameterSetIDelegate(nint p, nint name, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ParameterSetUIDelegate(nint p, nint name, uint value);

    private const int VtableIndex_SetI = 3;
    private const int VtableIndex_SetUI = 4;
    private const int VtableIndex_GetUI = 12;

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;
    private readonly IGameConfig gameConfig;

    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    // 按【函数地址】去重（不是虚表指针）：覆盖所有共享该函数的参数对象
    private readonly HashSet<nint> hookedFuncs = new();
    private readonly object installLock = new();
    private bool coreScanned, disposed;
    private readonly List<string> scannedModules = new();

    // 全分辨率缓存（任一对象读到 Width/Height>0 时更新）
    private uint fullW, fullH;

    // 诊断
    private int evalHits, getUiHits, setUiHits, widthReadHits, overwritten;
    private int outWHits, subWHits, dynHits;
    private uint lastPrev, lastNew;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> queried = new();

    public string Diagnostics =>
        $"[{Build}] Eval={evalHits} GetUI={getUiHits} SetUI={setUiHits} 函数hook={hookedFuncs.Count}\n" +
        $"OutW命中={outWHits} SubW命中={subWHits} 动态={dynHits} Width读取={widthReadHits} 改写={overwritten}\n" +
        $"NGX缓存分辨率={fullW}x{fullH} 真实分辨率={(TryGetTrueFullRes(out var tw, out var th) ? $"{tw}x{th}" : "读不到")} 改写 {lastPrev}->{lastNew}\n" +
        $"查询: {string.Join(", ", System.Linq.Enumerable.Take(queried.Keys, 18))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => hookedFuncs.Count > 0;

    public NgxHook(Configuration config, IPluginLog log, IGameInteropProvider interop, IGameConfig gameConfig)
    {
        this.config = config;
        this.log = log;
        this.interop = interop;
        this.gameConfig = gameConfig;
    }

    /// <summary>
    /// 从游戏配置读真实全屏分辨率（不受 DLSS 动态缩放影响）。
    /// 这是关键：NGX 参数里的 Width 在渲染时已被改成缩放后的值(1485)，不能当基准。
    /// </summary>
    private bool TryGetTrueFullRes(out uint w, out uint h)
    {
        w = 0; h = 0;
        try
        {
            if (gameConfig.TryGet(SystemConfigOption.ScreenWidth, out uint sw) &&
                gameConfig.TryGet(SystemConfigOption.ScreenHeight, out uint sh) && sw > 0 && sh > 0)
            { w = sw; h = sh; return true; }
            if (gameConfig.TryGet(SystemConfigOption.FullScreenWidth, out uint fw) &&
                gameConfig.TryGet(SystemConfigOption.FullScreenHeight, out uint fh) && fw > 0 && fh > 0)
            { w = fw; h = fh; return true; }
        }
        catch { }
        return false;
    }

    public void TryInstall()
    {
        if (disposed) return;
        lock (installLock)
        {
            if (!coreScanned) { coreScanned = true; ScanAndHook(); }
        }
    }

    private void ScanAndHook()
    {
        try
        {
            var candidates = new List<nint>();
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
            {
                var h = m.BaseAddress;
                if (GetProcAddress(h, "NVSDK_NGX_D3D11_EvaluateFeature") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_GetParameters") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_AllocateParameters") != 0)
                { candidates.Add(h); scannedModules.Add(m.ModuleName); }
            }
            if (candidates.Count == 0) { Status = $"[{Build}] 未发现 NGX 导出"; return; }
            foreach (var h in candidates)
            {
                HookEval(h);
                HookOut(h, "NVSDK_NGX_D3D11_AllocateParameters");
                HookOut(h, "NVSDK_NGX_D3D11_GetParameters");
                HookOut(h, "NVSDK_NGX_D3D11_GetCapabilityParameters");
            }
            Status = $"[{Build}] 已挂钩，等待参数对象";
            log.Information($"[FF14Dlss {Build}] 模块: {string.Join(", ", scannedModules)}");
        }
        catch (Exception ex) { Status = $"[{Build}] 扫描失败: {ex.Message}"; log.Error(ex, "[FF14Dlss] 扫描失败"); }
    }

    private void HookEval(nint mod)
    {
        var addr = GetProcAddress(mod, "NVSDK_NGX_D3D11_EvaluateFeature");
        if (addr == 0) return;
        try
        {
            EvaluateFeatureDelegate? orig = null;
            EvaluateFeatureDelegate d = (ctx, handle, parameters, cb) =>
            {
                Interlocked.Increment(ref evalHits);
                if (parameters != 0) TryHookFunctions(parameters);
                return orig!(ctx, handle, parameters, cb);
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<EvaluateFeatureDelegate>(addr, d);
            orig = hook.Original;
            hook.Enable();
            hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] Eval hook 失败: {ex.Message}"); }
    }

    private void HookOut(nint mod, string export)
    {
        var addr = GetProcAddress(mod, export);
        if (addr == 0) return;
        try
        {
            NgxParamOutDelegate? orig = null;
            NgxParamOutDelegate d = (outParams) =>
            {
                var r = orig!(outParams);
                if (outParams != 0) { var p = Marshal.ReadIntPtr(outParams); if (p != 0) TryHookFunctions(p); }
                return r;
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<NgxParamOutDelegate>(addr, d);
            orig = hook.Original;
            hook.Enable();
            hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] {export} hook 失败: {ex.Message}"); }
    }

    /// <summary>对每个参数对象，hook 它虚表里的函数【地址】（按地址去重）。</summary>
    private void TryHookFunctions(nint parameters)
    {
        lock (installLock)
        {
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;
                var setI = vtbl[VtableIndex_SetI];
                var setUI = vtbl[VtableIndex_SetUI];
                var getUI = vtbl[VtableIndex_GetUI];
                if (getUI == nint.Zero) return;
                try
                {
                    if (setI != nint.Zero && !hookedFuncs.Contains(setI)) HookSetI(setI);
                    if (setUI != nint.Zero && !hookedFuncs.Contains(setUI)) HookSetUI(setUI);
                    if (!hookedFuncs.Contains(getUI)) HookGetUI(getUI);
                }
                catch (Exception ex) { log.Error(ex, "[FF14Dlss] hook 函数失败"); }
            }
        }
    }

    private void HookSetI(nint addr)
    {
        ParameterSetIDelegate? orig = null;
        ParameterSetIDelegate d = (p, name, value) =>
        {
            var key = ReadName(name) ?? "";
            if (config.Enabled && config.ForcePerfQuality &&
                key.Equals("PerfQualityValue", StringComparison.OrdinalIgnoreCase))
                value = config.Preset.ToNgxQuality();
            orig!(p, name, value);
        };
        detours.Add(d);
        var hook = interop.HookFromAddress<ParameterSetIDelegate>(addr, d);
        orig = hook.Original;
        hook.Enable();
        hooks.Add(hook);
        hookedFuncs.Add(addr);
    }

    private void HookSetUI(nint addr)
    {
        ParameterSetUIDelegate? orig = null;
        ParameterSetUIDelegate d = (p, name, value) =>
        {
            Interlocked.Increment(ref setUiHits);
            var key = ReadName(name) ?? "";
            if (key.Equals("Width", StringComparison.OrdinalIgnoreCase) && value > fullW)
                Interlocked.Exchange(ref fullW, value);
            else if (key.Equals("Height", StringComparison.OrdinalIgnoreCase) && value > fullH)
                Interlocked.Exchange(ref fullH, value);
            orig!(p, name, value);
        };
        detours.Add(d);
        var hook = interop.HookFromAddress<ParameterSetUIDelegate>(addr, d);
        orig = hook.Original;
        hook.Enable();
        hooks.Add(hook);
        hookedFuncs.Add(addr);
    }

    private void HookGetUI(nint addr)
    {
        ParameterGetUIDelegate? orig = null;
        ParameterGetUIDelegate d = (nint p, nint name, out uint outVal) =>
        {
            Interlocked.Increment(ref getUiHits);
            var key = ReadName(name) ?? "";
            if (getUiHits <= 4000 && !string.IsNullOrEmpty(key))
                queried.TryAdd(key, 1);

            var ret = orig!(p, name, out outVal);

            // 任一对象读到有效 Width/Height，缓存为全分辨率基准
            if (key.Equals("Width", StringComparison.OrdinalIgnoreCase) && outVal > 0)
            { Interlocked.Exchange(ref fullW, outVal); Interlocked.Increment(ref widthReadHits); }
            else if (key.Equals("Height", StringComparison.OrdinalIgnoreCase) && outVal > 0)
                Interlocked.Exchange(ref fullH, outVal);

            if (ret != 1 || !config.Enabled) return ret; // Success=1

            // 目标参数：OutWidth/Height（传统）+ 新版 subrect + 动态范围
            bool isDynamic = key.StartsWith("DLSS.Get.Dynamic", StringComparison.OrdinalIgnoreCase);
            bool isSubW = key.Equals("DLSS.Render.Subrect.Dimensions.Width", StringComparison.OrdinalIgnoreCase);
            bool isSubH = key.Equals("DLSS.Render.Subrect.Dimensions.Height", StringComparison.OrdinalIgnoreCase);
            bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase) || isSubW ||
                (config.LockDynamicRange && isDynamic &&
                 (key.Equals("DLSS.Get.Dynamic.Max.Render.Width", StringComparison.OrdinalIgnoreCase) ||
                  key.Equals("DLSS.Get.Dynamic.Min.Render.Width", StringComparison.OrdinalIgnoreCase)));
            bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase) || isSubH ||
                (config.LockDynamicRange && isDynamic &&
                 (key.Equals("DLSS.Get.Dynamic.Max.Render.Height", StringComparison.OrdinalIgnoreCase) ||
                  key.Equals("DLSS.Get.Dynamic.Min.Render.Height", StringComparison.OrdinalIgnoreCase)));

            if (isSubW) Interlocked.Increment(ref subWHits);
            if (key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref outWHits);
            if (isDynamic && (isOutW || isOutH)) Interlocked.Increment(ref dynHits);
            if (!isOutW && !isOutH) return ret;

            // 关键修复：优先用游戏配置的真实全屏分辨率（NGX 的 Width 已被动态缩放污染）
            uint fw = fullW, fh = fullH;
            if (!TryGetTrueFullRes(out var trueW, out var trueH))
            {
                // 回退：取 NGX 缓存与当前值的最大者（当前值至少不会被缩得更小）
                if (outVal > fw && (isOutW ? true : false)) fw = outVal;
            }
            else { fw = trueW; fh = trueH; }
            if (fw == 0 || fh == 0) return ret;
            var pct = config.Preset.ScalePercent(config.CustomScalePercent);
            uint prev = outVal;
            if (isOutW) outVal = (uint)Math.Round(fw * pct / 100.0);
            else outVal = (uint)Math.Round(fh * pct / 100.0);
            if (isDynamic)
            {
                bool isMin = key.IndexOf(".Min.", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isMin && outVal > 0) outVal -= 1;
            }
            if (outVal != prev) Interlocked.Increment(ref overwritten);
            lastPrev = prev; lastNew = outVal;
            return ret;
        };
        detours.Add(d);
        var hook = interop.HookFromAddress<ParameterGetUIDelegate>(addr, d);
        orig = hook.Original;
        hook.Enable();
        hooks.Add(hook);
        hookedFuncs.Add(addr);
        Status = $"[{Build}] 运行中：已 hook {hookedFuncs.Count} 个 NGX 函数";
        log.Information($"[FF14Dlss {Build}] hook 函数 #{hookedFuncs.Count}");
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
        Status = "已卸载";
    }
}
