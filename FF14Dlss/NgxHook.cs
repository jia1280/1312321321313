using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// hook 游戏进程内实际加载的 NGX 实现，逐行复刻 DLSSTweaks 的 GetUI/SetI 逻辑接管 DLSS 渲染比例。
/// hook 所有导出 NGX 的模块、所有参数对象虚表，每个 detour 闭包捕获自己的 Original（不共享，避免串台）。
/// 全分辨率从任一对象读到 Width/Height>0 时缓存，改写 OutWidth/OutHeight 用该缓存。
/// 零 DLSSTweaks 依赖。
/// </summary>
public sealed class NgxHook : IDisposable
{
    public const string Build = "v2.1";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NgxParamOutDelegate(nint outParameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int EvaluateFeatureDelegate(nint ctx, nint handle, nint parameters, nint callback);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ParameterGetUIDelegate(nint parameter, nint name, out uint outValue);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ParameterSetIDelegate(nint parameter, nint name, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ParameterSetUIDelegate(nint parameter, nint name, uint value);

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
    private readonly HashSet<nint> hookedVtables = new();
    private readonly object installLock = new();
    private bool coreScanned, disposed;
    private readonly List<string> scannedModules = new();

    // 全局缓存：全分辨率（任一参数对象读到 Width>0 时更新）
    private uint fullW, fullH;

    // 诊断
    private int evalHits, getUiHits, setUiHits, setIHits, overwritten;
    private int outWHits, dynHits, widthReadHits;
    private uint lastPrev, lastNew, setSubWNew;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> queried = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> writtenWidthNames = new();

    public string Diagnostics =>
        $"[{Build}] Eval={evalHits} GetUI={getUiHits} SetUI={setUiHits} 虚表={hookedVtables.Count}\n" +
        $"OutW命中={outWHits} 动态={dynHits} Width读取={widthReadHits} 改写={overwritten}\n" +
        $"全分辨率缓存={fullW}x{fullH} SetUI改写SubW={setSubWNew} 改写={overwritten}\n" +
        $"写入Width参数: {string.Join(", ", System.Linq.Enumerable.Take(writtenWidthNames.Keys, 16))}\n" +
        $"查询: {string.Join(", ", System.Linq.Enumerable.Take(queried.Keys, 14))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => hookedVtables.Count > 0;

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
                {
                    candidates.Add(h);
                    scannedModules.Add(m.ModuleName);
                }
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
                if (parameters != 0) TryHookVtable(parameters);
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
                if (outParams != 0) { var p = Marshal.ReadIntPtr(outParams); if (p != 0) TryHookVtable(p); }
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

    private void TryHookVtable(nint parameters)
    {
        lock (installLock)
        {
            unsafe
            {
                var vtbl = *(nint**)parameters;
                if (vtbl == null) return;
                if (hookedVtables.Contains((nint)vtbl)) return;
                var setI = vtbl[VtableIndex_SetI];
                var setUI = vtbl[VtableIndex_SetUI];
                var getUI = vtbl[VtableIndex_GetUI];
                if (setI == nint.Zero || getUI == nint.Zero) return;
                try
                {
                    // SetI 闭包
                    ParameterSetIDelegate? setIOrig = null;
                    ParameterSetIDelegate setID = (p, name, value) =>
                    {
                        var key = ReadName(name) ?? "";
                        if (config.Enabled && config.ForcePerfQuality &&
                            key.Equals("PerfQualityValue", StringComparison.OrdinalIgnoreCase))
                            value = config.Preset.ToNgxQuality();
                        setIOrig!(p, name, value);
                    };
                    detours.Add(setID);
                    var setIHook = interop.HookFromAddress<ParameterSetIDelegate>(setI, setID);
                    setIOrig = setIHook.Original;
                    setIHook.Enable();
                    hooks.Add(setIHook);

                    // SetUI 闭包：捕获全分辨率（取最大值），记录写入参数
                    if (setUI != nint.Zero)
                    {
                        ParameterSetUIDelegate? setUIOrig = null;
                        ParameterSetUIDelegate setUID = (p, name, value) =>
                        {
                            Interlocked.Increment(ref setUiHits);
                            var key = ReadName(name) ?? "";

                            // 记录所有写入的 Width 类参数（带值），确认 DLSS4 到底写哪个
                            if (setUiHits <= 2000 &&
                                (key.IndexOf("Width", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 key.IndexOf("Height", StringComparison.OrdinalIgnoreCase) >= 0))
                                writtenWidthNames.TryAdd($"{key}={value}", 1);

                            if (key.Equals("Width", StringComparison.OrdinalIgnoreCase) && value > fullW)
                                Interlocked.Exchange(ref fullW, value);
                            else if (key.Equals("Height", StringComparison.OrdinalIgnoreCase) && value > fullH)
                                Interlocked.Exchange(ref fullH, value);

                            // DLSS4 显式 subrect：改写游戏写入的渲染区域尺寸
                            // 只有在用全局输出尺寸(2560/1440)写入时才按比例缩，避免缩放已缩放的值
                            if (config.Enabled)
                            {
                                var pct = config.Preset.ScalePercent(config.CustomScalePercent);
                                bool subW = key.Equals("DLSS.Render.Subrect.Dimensions.Width", StringComparison.OrdinalIgnoreCase);
                                bool subH = key.Equals("DLSS.Render.Subrect.Dimensions.Height", StringComparison.OrdinalIgnoreCase);
                                uint baseW = fullW > 0 ? fullW : 2560u;
                                uint baseH = fullH > 0 ? fullH : 1440u;
                                // 只改接近全分辨率的写入值（>80% 全分辨率），避免把已经缩放的值再缩
                                if (subW && value >= baseW * 8 / 10)
                                { value = (uint)Math.Round(baseW * pct / 100.0); Interlocked.Increment(ref overwritten); setSubWNew = value; }
                                else if (subH && value >= baseH * 8 / 10)
                                { value = (uint)Math.Round(baseH * pct / 100.0); Interlocked.Increment(ref overwritten); }
                            }
                            setUIOrig!(p, name, value);
                        };
                        detours.Add(setUID);
                        var setUIHook = interop.HookFromAddress<ParameterSetUIDelegate>(setUI, setUID);
                        setUIOrig = setUIHook.Original;
                        setUIHook.Enable();
                        hooks.Add(setUIHook);
                    }

                    // GetUI 闭包：每个虚表独立 original
                    ParameterGetUIDelegate? getUIOrig = null;
                    ParameterGetUIDelegate getUID = (nint p, nint name, out uint outVal) =>
                    {
                        Interlocked.Increment(ref getUiHits);
                        var key = ReadName(name) ?? "";
                        if (getUiHits <= 3000 && !string.IsNullOrEmpty(key))
                            queried.TryAdd(key, 1);

                        var ret = getUIOrig!(p, name, out outVal);

                        // 任一对象读到 Width/Height > 0，更新全分辨率缓存
                        if (key.Equals("Width", StringComparison.OrdinalIgnoreCase) && outVal > 0)
                        { Interlocked.Exchange(ref fullW, outVal); Interlocked.Increment(ref widthReadHits); }
                        else if (key.Equals("Height", StringComparison.OrdinalIgnoreCase) && outVal > 0)
                            Interlocked.Exchange(ref fullH, outVal);

                        if (ret != 1 || !config.Enabled) return ret; // Success=1

                        bool isDynamic = key.StartsWith("DLSS.Get.Dynamic", StringComparison.OrdinalIgnoreCase);
                        bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase) ||
                            (config.LockDynamicRange && isDynamic &&
                             (key.Equals("DLSS.Get.Dynamic.Max.Render.Width", StringComparison.OrdinalIgnoreCase) ||
                              key.Equals("DLSS.Get.Dynamic.Min.Render.Width", StringComparison.OrdinalIgnoreCase)));
                        bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase) ||
                            (config.LockDynamicRange && isDynamic &&
                             (key.Equals("DLSS.Get.Dynamic.Max.Render.Height", StringComparison.OrdinalIgnoreCase) ||
                              key.Equals("DLSS.Get.Dynamic.Min.Render.Height", StringComparison.OrdinalIgnoreCase)));
                        if (key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref outWHits);
                        if (isDynamic && (isOutW || isOutH)) Interlocked.Increment(ref dynHits);
                        if (!isOutW && !isOutH) return ret;

                        uint fw = fullW, fh = fullH;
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
                    detours.Add(getUID);
                    var getUIHook = interop.HookFromAddress<ParameterGetUIDelegate>(getUI, getUID);
                    getUIOrig = getUIHook.Original;
                    getUIHook.Enable();
                    hooks.Add(getUIHook);

                    hookedVtables.Add((nint)vtbl);
                    Status = $"[{Build}] 运行中：已接管 {hookedVtables.Count} 个虚表";
                    log.Information($"[FF14Dlss {Build}] 接管虚表 #{hookedVtables.Count}");
                }
                catch (Exception ex)
                {
                    log.Error(ex, "[FF14Dlss] hook 虚表失败");
                }
            }
        }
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
