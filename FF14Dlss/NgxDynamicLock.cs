using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 精确复刻 DLSSTweaks：只改 GetUI 的 OutWidth/OutHeight 与 DLSS.Get.Dynamic.Min/Max.Render.*，
/// 绝不改 DLSS.Render.Subrect.*（那是输入纹理描述，改了必然错位/放大）。
///
/// 反汇编依据（ffxiv_dx11.exe 0x140374D9A 起，游戏自己的 DLSS 设置函数）：
///   SetUI("Width"/"Height", 全分辨率) -> SetI("PerfQualityValue") -> CreateFeature
///   -> GetUI("OutWidth"/"OutHeight")            ← 用返回值决定渲染尺寸
///   -> GetUI("DLSS.Get.Dynamic.Max/Min.Render.Width/Height") ← 决定 DRS 范围
/// 所以在这几个 GetUI 上返回 全分辨率×比例，即可锁定渲染比例且不影响纹理一致性。
///
/// 关键：hook 必须在 AllocateParameters/GetParameters 返回时立即安装，
/// 因为上述代码只在 CreateFeature 阶段跑一次，晚于每帧的 EvaluateFeature。
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn5";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NgxParamOut(nint outParams);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EvalDelegate(nint ctx, nint handle, nint parameters, nint cb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetUIDelegate(nint p, nint name, out uint outVal);

    private const int VtableIndex_GetUI = 12;

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    private readonly HashSet<nint> hookedGetUi = new();
    private readonly object installLock = new();
    private bool scanned, disposed;

    // 全分辨率：从 IGameConfig 读一次后缓存（避免高频回调里反复查）
    private uint fullW, fullH;
    private int fullResReads;

    private int getUiHits, outWHits, outHHits, dynHits, overwritten;
    private uint lastIn, lastOut;
    private string lastName = "";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> queried = new();

    public string Diagnostics =>
        $"[NGX {Build}] GetUI={getUiHits} OutW={outWHits} OutH={outHHits} Dynamic={dynHits} 改写={overwritten} 函数={hookedGetUi.Count}\n" +
        $"最后: {lastName} {lastIn}->{lastOut}\n" +
        $"全分辨率={fullW}x{fullH} (读取{fullResReads}次) 目标={config.Preset.ScalePercent(config.CustomScalePercent)}%\n" +
        $"查询采样: {string.Join(", ", System.Linq.Enumerable.Take(queried.Keys, 12))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => outWHits > 0 || dynHits > 0;

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
        this.interop = interop;
    }

    private void RefreshFullRes()
    {
        if (fullW != 0 && fullH != 0) return;
        try
        {
            if (gameConfig.TryGet(SystemConfigOption.ScreenWidth, out uint sw) &&
                gameConfig.TryGet(SystemConfigOption.ScreenHeight, out uint sh) && sw > 0 && sh > 0)
            { fullW = sw; fullH = sh; }
            else if (gameConfig.TryGet(SystemConfigOption.FullScreenWidth, out uint fw) &&
                     gameConfig.TryGet(SystemConfigOption.FullScreenHeight, out uint fh) && fw > 0 && fh > 0)
            { fullW = fw; fullH = fh; }
            if (fullW != 0) Interlocked.Increment(ref fullResReads);
        }
        catch { }
    }

    public void TryInstall()
    {
        if (disposed) return;
        // 每帧重试读全分辨率：游戏启动早期 IGameConfig 可能还没就绪
        if (fullW == 0 || fullH == 0) RefreshFullRes();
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
                    Status = $"[{Build}] 已挂钩，等待参数对象";
                    log.Information($"[FF14Dlss {Build}] 已装");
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
                if (parameters != 0) TryHookGetUi(parameters);
                return orig!(ctx, handle, parameters, cb);
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<EvalDelegate>(addr, d);
            orig = hook.Original; hook.Enable(); hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] Eval hook 失败: {ex.Message}"); }
    }

    /// <summary>参数对象一出现就 hook GetUI —— 必须早于游戏 CreateFeature 里的那次 GetUI。</summary>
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
                if (outParams != 0)
                {
                    var p = Marshal.ReadIntPtr(outParams);
                    if (p != 0) TryHookGetUi(p);
                }
                return r;
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<NgxParamOut>(addr, d);
            orig = hook.Original; hook.Enable(); hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] {export} hook 失败: {ex.Message}"); }
    }

    private void TryHookGetUi(nint parameters)
    {
        lock (installLock)
        {
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;
                var getUi = vtbl[VtableIndex_GetUI];
                if (getUi == nint.Zero || hookedGetUi.Contains(getUi)) return;
                try
                {
                    RefreshFullRes();

                    GetUIDelegate? orig = null;
                    GetUIDelegate d = (nint p, nint name, out uint outVal) =>
                    {
                        Interlocked.Increment(ref getUiHits);
                        var key = Marshal.PtrToStringAnsi(name) ?? "";
                        if (getUiHits <= 5000 && !string.IsNullOrEmpty(key))
                            queried.TryAdd(key, 1);

                        var ret = orig!(p, name, out outVal);
                        if (!config.Enabled || ret != 1) return ret;
                        if (fullW == 0 || fullH == 0) return ret;

                        // 只改这三类（DLSSTweaks 的做法），绝不动 DLSS.Render.Subrect.*
                        bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase);
                        bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase);
                        bool isDynMaxW = key.Equals("DLSS.Get.Dynamic.Max.Render.Width", StringComparison.OrdinalIgnoreCase);
                        bool isDynMaxH = key.Equals("DLSS.Get.Dynamic.Max.Render.Height", StringComparison.OrdinalIgnoreCase);
                        bool isDynMinW = key.Equals("DLSS.Get.Dynamic.Min.Render.Width", StringComparison.OrdinalIgnoreCase);
                        bool isDynMinH = key.Equals("DLSS.Get.Dynamic.Min.Render.Height", StringComparison.OrdinalIgnoreCase);

                        if (!isOutW && !isOutH && !isDynMaxW && !isDynMaxH && !isDynMinW && !isDynMinH)
                            return ret;

                        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
                        bool isWidth = isOutW || isDynMaxW || isDynMinW;
                        uint target = (uint)Math.Round((isWidth ? fullW : fullH) * pct / 100.0);
                        if (target == 0) return ret;
                        // 动态最小值留 1px 差，避免 min==max 导致部分游戏关闭 DLSS
                        if (isDynMinW || isDynMinH) target = Math.Max(1u, target - 1);

                        if (isOutW) Interlocked.Increment(ref outWHits);
                        if (isOutH) Interlocked.Increment(ref outHHits);
                        if (isDynMaxW || isDynMaxH || isDynMinW || isDynMinH) Interlocked.Increment(ref dynHits);

                        lastIn = outVal; lastOut = target; lastName = key;
                        if (outVal != target) Interlocked.Increment(ref overwritten);
                        outVal = target;
                        return ret;
                    };
                    detours.Add(d);
                    var hook = interop.HookFromAddress<GetUIDelegate>(getUi, d);
                    orig = hook.Original;
                    hook.Enable();
                    hooks.Add(hook);
                    hookedGetUi.Add(getUi);
                    Status = $"[{Build}] 运行中：已接管 {hookedGetUi.Count} 个 GetUI";
                    log.Information($"[FF14Dlss {Build}] GetUI 已接管 #{hookedGetUi.Count} 全分辨率={fullW}x{fullH}");
                }
                catch (Exception ex) { log.Debug($"[FF14Dlss] GetUI hook 失败: {ex.Message}"); }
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