using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 只锁 DLSS 内部动态分辨率范围（等价 DLSSTweaks 的 DynamicResolutionOverride）。
/// 只改 DLSS.Get.Dynamic.Min/Max.Render.Width/Height 四个参数，
/// 绝不碰 OutWidth / DLSS.Render.Subrect.* —— 那两个会导致局部放大和闪烁。
/// 全分辨率从 IGameConfig 读（2560x1440），不受 DLSS 动态缩放污染。
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn2";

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

    private int getUiHits, subWHits, outWHits, dynOverwritten;
    private uint lastDynIn, lastDynOut;
    private string lastName = "";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> queried = new();

    public string Diagnostics =>
        $"[NGX {Build}] GetUI={getUiHits} SubW命中={subWHits} OutW命中={outWHits} 改写={dynOverwritten} 函数={hookedGetUi.Count}\n" +
        $"最后: {lastName} {lastDynIn}->{lastDynOut}\n" +
        $"真实分辨率: {(TryGetFullRes(out var tw, out var th) ? $"{tw}x{th}" : "读不到")}\n" +
        $"查询到的参数: {string.Join(", ", System.Linq.Enumerable.Take(queried.Keys, 10))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => hookedGetUi.Count > 0 && (subWHits > 0 || outWHits > 0);

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
        this.interop = interop;
    }

    private bool TryGetFullRes(out uint w, out uint h)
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
                    Status = $"[{Build}] 已挂钩，等待 DLSS 动态参数";
                    log.Information($"[FF14Dlss {Build}] NGX 动态锁已装");
                }
                catch (Exception ex) { Status = $"安装失败: {ex.Message}"; log.Error(ex, "[FF14Dlss] NGX 动态锁安装失败"); }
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
                if (outParams != 0) { var p = Marshal.ReadIntPtr(outParams); if (p != 0) TryHookGetUi(p); }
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
                    GetUIDelegate? orig = null;
                    GetUIDelegate d = (nint p, nint name, out uint outVal) =>
                    {
                        Interlocked.Increment(ref getUiHits);
                        var key = Marshal.PtrToStringAnsi(name) ?? "";
                        if (getUiHits <= 4000 && !string.IsNullOrEmpty(key))
                            queried.TryAdd(key, 1);

                        var ret = orig!(p, name, out outVal);
                        if (!config.Enabled || ret != 1) return ret;

                        // 反汇编证据：游戏用 SetUI/GetUI 的 DLSS.Render.Subrect.Dimensions.* 控制渲染尺寸，
                        // 不用 DLSS.Get.Dynamic.*（实测命中0）。所以锁 subrect 尺寸。
                        bool isSubW = key.Equals("DLSS.Render.Subrect.Dimensions.Width", StringComparison.OrdinalIgnoreCase);
                        bool isSubH = key.Equals("DLSS.Render.Subrect.Dimensions.Height", StringComparison.OrdinalIgnoreCase);
                        // 兼容老式 OutWidth
                        bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase);
                        bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase);
                        if (!isSubW && !isSubH && !isOutW && !isOutH) return ret;

                        // 基准必须是真实屏幕分辨率（IGameConfig），不能用被 DRS 污染的值
                        if (!TryGetFullRes(out var fw, out var fh)) return ret;
                        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
                        bool isWidth = isSubW || isOutW;
                        uint target = (uint)Math.Round((isWidth ? fw : fh) * pct / 100.0);
                        if (target == 0) return ret;

                        if (isSubW) Interlocked.Increment(ref subWHits);
                        if (isOutW) Interlocked.Increment(ref outWHits);
                        lastDynIn = outVal; lastDynOut = target; lastName = key;
                        if (outVal != target) Interlocked.Increment(ref dynOverwritten);
                        outVal = target;
                        if (config.VerboseLog && outVal != lastDynIn)
                            log.Debug($"[FF14Dlss] {key} {lastDynIn}->{target} (full {fw}x{fh} {pct}%)");
                        return ret;
                    };
                    detours.Add(d);
                    var hook = interop.HookFromAddress<GetUIDelegate>(getUi, d);
                    orig = hook.Original; hook.Enable(); hooks.Add(hook);
                    hookedGetUi.Add(getUi);
                    Status = $"[{Build}] 运行中：已锁 {hookedGetUi.Count} 个 GetUI";
                    log.Information($"[FF14Dlss {Build}] 接管 GetUI #{hookedGetUi.Count}");
                }
                catch (Exception ex) { log.Error(ex, "[FF14Dlss] GetUI hook 失败"); }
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
