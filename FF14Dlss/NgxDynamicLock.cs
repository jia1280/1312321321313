using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 改 SetUI 写入的 OutWidth/OutHeight，锁定 DLSS 渲染纹理尺寸。
///
/// 依据：诊断抓到游戏每帧 SetUI 两组值 ——
///   OutWidth=2560（全屏）、OutWidth=1485（实际渲染）
/// 而 DLSS.Render.Subrect.* 是子区域描述（改它会错位，dyn2/dyn3 已验证）。
/// 纹理是按 SetUI 的 OutWidth/OutHeight 建的，所以改这里能让
/// 纹理尺寸 = DLSS 认知尺寸 = 目标值，三者一致，不错位也不随 DRS 波动。
///
/// vtable 槽位经反汇编确认：SetUI = idx4 (0x20)、GetUI = idx12 (0x60)。
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn11";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NgxParamOut(nint outParams);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EvalDelegate(nint ctx, nint handle, nint parameters, nint cb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetUIDelegate(nint p, nint name, uint val);

    private const int VtableIndex_SetUI = 4;

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    private readonly HashSet<nint> hookedSetUi = new();
    private readonly object installLock = new();
    private bool scanned, disposed;

    private uint fullW, fullH;
    private int fullResReads, setUiHits, outWHits, outHHits, rewritten;
    private uint lastIn, lastOut;
    private string lastName = "";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> written = new();

    public string Diagnostics =>
        $"[{Build}] SetUI={setUiHits} OutW={outWHits} OutH={outHHits} 改写={rewritten} hooks={hookedSetUi.Count}\n" +
        $"状态: {Status}\n" +
        $"最后: {lastName} {lastIn}->{lastOut}  目标={config.Preset.ScalePercent(config.CustomScalePercent)}%\n" +
        $"全分辨率={fullW}x{fullH}  写入参数: {string.Join(", ", System.Linq.Enumerable.Take(written.Keys, 8))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => outWHits > 0 || outHHits > 0;

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop, ISigScanner _)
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
        if (fullW == 0 || fullH == 0) RefreshFullRes();
        if (scanned) return;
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
            Status = $"[{Build}] 已挂钩，等待 SetUI";
            log.Information($"[FF14Dlss {Build}] 已装");
        }
        catch (Exception ex) { Status = $"安装失败: {ex.Message}"; log.Error(ex, "[FF14Dlss] 安装失败"); }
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
                if (parameters != 0) TryHookSetUi(parameters);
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
                if (outParams != 0)
                {
                    var p = Marshal.ReadIntPtr(outParams);
                    if (p != 0) TryHookSetUi(p);
                }
                return r;
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<NgxParamOut>(addr, d);
            orig = hook.Original; hook.Enable(); hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] {export} hook 失败: {ex.Message}"); }
    }

    private void TryHookSetUi(nint parameters)
    {
        lock (installLock)
        {
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;
                var setUi = vtbl[VtableIndex_SetUI];
                if (setUi == nint.Zero || hookedSetUi.Contains(setUi)) return;
                try
                {
                    SetUIDelegate? orig = null;
                    SetUIDelegate d = (nint p, nint name, uint val) =>
                    {
                        Interlocked.Increment(ref setUiHits);
                        var key = Marshal.PtrToStringAnsi(name) ?? "";
                        if (setUiHits <= 4000 && !string.IsNullOrEmpty(key))
                            written.TryAdd($"{key}={val}", 1);

                        bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase);
                        bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase);
                        if (config.Enabled && (isOutW || isOutH) && fullW > 0 && fullH > 0)
                        {
                            var pct = config.Preset.ScalePercent(config.CustomScalePercent);
                            uint target = (uint)Math.Round((isOutW ? fullW : fullH) * pct / 100.0);
                            if (target > 0)
                            {
                                if (isOutW) Interlocked.Increment(ref outWHits);
                                if (isOutH) Interlocked.Increment(ref outHHits);
                                lastIn = val; lastOut = target; lastName = key;
                                if (val != target) Interlocked.Increment(ref rewritten);
                                val = target;
                            }
                        }
                        orig!(p, name, val);
                    };
                    detours.Add(d);
                    var hook = interop.HookFromAddress<SetUIDelegate>(setUi, d);
                    orig = hook.Original;
                    hook.Enable();
                    hooks.Add(hook);
                    hookedSetUi.Add(setUi);
                    Status = $"[{Build}] 运行中：已接管 SetUI #{hookedSetUi.Count}";
                    log.Information($"[FF14Dlss {Build}] SetUI 已接管 全分辨率={fullW}x{fullH}");
                }
                catch (Exception ex) { log.Debug($"[FF14Dlss] SetUI hook 失败: {ex.Message}"); }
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