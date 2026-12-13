using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// hook 游戏进程内【实际加载】的 NGX 实现，接管 DLSS 渲染比例。
/// 不猜模块名/路径：枚举所有模块，凡导出 NVSDK_NGX_D3D11_* 的全部 hook（含主 exe 静态链接的情况）。
/// 参数对象只要从任一入口出现就 hook 它的虚表 SetI/GetUI。
/// 零 DLSSTweaks 依赖，跨 DLSS 版本通用。
/// </summary>
public sealed class NgxHook : IDisposable
{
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

    private const int VtableIndex_SetI = 3;
    private const int VtableIndex_GetUI = 12;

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
    // 缓存 NGX 参数名的 ANSI 指针（只分配一次，避免高频回调里反复 pin）
    private readonly nint ptrWidth = Marshal.StringToHGlobalAnsi("Width");
    private readonly nint ptrHeight = Marshal.StringToHGlobalAnsi("Height");

    // 保活所有 delegate 和 hook
    private readonly List<Delegate> detours = new();
    private readonly List<IDisposable> hooks = new();
    private Hook<ParameterGetUIDelegate>? getUiHook;
    private Hook<ParameterSetIDelegate>? setIHook;

    private readonly object installLock = new();
    private bool coreScanned, paramHooked, disposed;
    private readonly List<string> scannedModules = new();

    // 诊断计数
    private int evalHits, allocHits, getParamsHits, getUiHits, setIHits, paramPtrNull;
    private int outWHits, outHHits, dynHits, overwritten;
    private uint lastOutWOrig, lastOutWNew, lastFullW, lastFullH;
    private int lastRet;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> seenNames = new();

    public string Diagnostics =>
        $"Eval={evalHits} Alloc={allocHits} GetParams={getParamsHits} GetUI={getUiHits} SetI={setIHits}\n" +
        $"OutW命中={outWHits} OutH命中={outHHits} 动态={dynHits} 已改写={overwritten}\n" +
        $"最后OutW: {lastOutWOrig}->{lastOutWNew}, ret={lastRet}, Full={lastFullW}x{lastFullH}\n" +
        $"参数名采样: {string.Join(", ", System.Linq.Enumerable.Take(seenNames.Keys, 24))}\n" +
        $"模块[{string.Join(", ", scannedModules)}]";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => paramHooked;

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
            // 收集所有含 NGX 导出的模块（主 exe 与 DLL 都要，因为 NGX 可能静态链接进 exe）
            var candidates = new List<(nint h, string name)>();
            foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
            {
                var h = m.BaseAddress;
                if (GetProcAddress(h, "NVSDK_NGX_D3D11_EvaluateFeature") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_AllocateParameters") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_GetParameters") != 0 ||
                    GetProcAddress(h, "NVSDK_NGX_D3D11_GetCapabilityParameters") != 0)
                {
                    candidates.Add((h, m.ModuleName));
                }
            }

            if (candidates.Count == 0)
            {
                Status = "未发现 NGX 核心导出（进出一次游戏触发 DLSS 加载）";
                return;
            }

            foreach (var (h, name) in candidates)
            {
                scannedModules.Add(name);
                TryHookModule(h, name);
            }

            Status = $"已挂钩 {hooks.Count} 个 NGX 入口，等待参数对象";
            log.Information($"[FF14Dlss] 扫描到 NGX 模块: {string.Join(", ", scannedModules)}; hook 数={hooks.Count}");
        }
        catch (Exception ex)
        {
            Status = $"扫描失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] 扫描 NGX 模块失败");
        }
    }

    private void TryHookModule(nint h, string modName)
    {
        HookEvalExport(h, "NVSDK_NGX_D3D11_EvaluateFeature");
        HookParamExport(h, "NVSDK_NGX_D3D11_AllocateParameters", isCap: false);
        HookParamExport(h, "NVSDK_NGX_D3D11_GetParameters", isCap: false);
        HookParamExport(h, "NVSDK_NGX_D3D11_GetCapabilityParameters", isCap: true);
    }

    private void HookEvalExport(nint mod, string export)
    {
        var addr = GetProcAddress(mod, export);
        if (addr == 0) return;
        try
        {
            // 每个 hook 用自己的闭包捕获 original，绝不共享变量（多模块时不能串台）。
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
        catch (Exception ex) { log.Debug($"[FF14Dlss] hook {export}@{mod} 失败: {ex.Message}"); }
    }

    private void HookParamExport(nint mod, string export, bool isCap)
    {
        var addr = GetProcAddress(mod, export);
        if (addr == 0) return;
        try
        {
            // 闭包捕获各自 original；先建 hook 拿到 Original 再 Enable，绝不在回调里查表。
            NgxParamOutDelegate? original = null;
            NgxParamOutDelegate d = (outParams) =>
            {
                if (!isCap) Interlocked.Increment(ref allocHits);
                var r = original!(outParams);           // 先调用原函数，让参数对象真正创建出来
                if (outParams != 0)
                {
                    var p = Marshal.ReadIntPtr(outParams);
                    if (p != 0) TryHookParameters(p);
                    else Interlocked.Increment(ref paramPtrNull);
                }
                return r;
            };
            detours.Add(d);
            var hook = interop.HookFromAddress<NgxParamOutDelegate>(addr, d);
            original = hook.Original;
            hook.Enable();
            hooks.Add(hook);
        }
        catch (Exception ex) { log.Debug($"[FF14Dlss] hook {export}@{mod} 失败: {ex.Message}"); }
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

                    setIHook = interop.HookFromAddress<ParameterSetIDelegate>(setIPtr, (p, name, value) =>
                    {
                        Interlocked.Increment(ref setIHits);
                        // 同样的字符串匹配，统一时序/方式
                        string? skey = null;
                        if (name != nint.Zero) { try { skey = Marshal.PtrToStringAnsi(name); } catch { } }
                        if (config.Enabled && config.ForcePerfQuality && skey == "PerfQualityValue")
                            value = config.Preset.ToNgxQuality();
                        setIHook!.Original(p, name, value);
                    });
                    getUiHook = interop.HookFromAddress<ParameterGetUIDelegate>(getUiPtr, GetUIDetour);
                    setIHook.Enable();
                    getUiHook.Enable();
                    paramHooked = true;
                    Status = "运行中：档位与动态范围已接管";
                    log.Information("[FF14Dlss] NGX 参数虚表已接管");
                }
            }
            catch (Exception ex)
            {
                Status = $"参数 hook 失败: {ex.Message}";
                log.Error(ex, "[FF14Dlss] hook 参数虚表失败");
            }
        }
    }

    private int GetUIDetour(nint parameter, nint name, out uint outValue)
    {
        var n = Interlocked.Increment(ref getUiHits);

        // 关键修复：和采样用完全相同的方式、在调用原函数【之前】读取参数名。
        // 之前用逐字节 NameEquals 且在原函数之后调用，导致 OutW 命中恒为 0。
        string? key = null;
        if (name != nint.Zero)
        {
            try { key = Marshal.PtrToStringAnsi(name); } catch { }
        }
        if (n <= 4000 && key != null)
        {
            try { seenNames.TryAdd(key, 1); } catch { }
        }

        var isOutW = key == "OutWidth";
        var isOutH = key == "OutHeight";
        var isMaxW = config.LockDynamicRange && key == "DLSS.Get.Dynamic.Max.Render.Width";
        var isMaxH = config.LockDynamicRange && key == "DLSS.Get.Dynamic.Max.Render.Height";
        var isMinW = config.LockDynamicRange && key == "DLSS.Get.Dynamic.Min.Render.Width";
        var isMinH = config.LockDynamicRange && key == "DLSS.Get.Dynamic.Min.Render.Height";

        var ret = getUiHook!.Original(parameter, name, out outValue);

        if (isOutW) Interlocked.Increment(ref outWHits);
        if (isOutH) Interlocked.Increment(ref outHHits);
        if (isMaxW || isMaxH || isMinW || isMinH) Interlocked.Increment(ref dynHits);

        // 记录最近一次 OutWidth 的原始值和 ret（判断 ret 是否为 1、值从哪来）
        if (isOutW)
        {
            lastOutWOrig = outValue;
            lastRet = ret;
        }

        if (!config.Enabled) return ret;
        // ret 可能不是严格的 1；只要参数名匹配就尝试改写，不再用 ret 卡住。
        if (!isOutW && !isOutH && !(config.LockDynamicRange && (isMaxW || isMaxH || isMinW || isMinH)))
            return ret;

        var original = getUiHook!.Original;
        original(parameter, ptrWidth, out var fullW);
        original(parameter, ptrHeight, out var fullH);
        lastFullW = fullW; lastFullH = fullH;
        if (fullW == 0 || fullH == 0) return ret;

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint rw = (uint)Math.Round(fullW * pct / 100.0);
        uint rh = (uint)Math.Round(fullH * pct / 100.0);
        if (rw == 0 || rh == 0) return ret;

        var prev = outValue;
        if (isOutW) outValue = rw;
        else if (isOutH) outValue = rh;
        else if (config.LockDynamicRange)
        {
            if (isMaxW) outValue = rw;
            else if (isMaxH) outValue = rh;
            else if (isMinW) outValue = Math.Max(1u, rw - 1);
            else if (isMinH) outValue = Math.Max(1u, rh - 1);
        }
        if (outValue != prev) Interlocked.Increment(ref overwritten);
        if (isOutW) lastOutWNew = outValue;

        if (config.VerboseLog && isOutW)
            log.Debug($"[FF14Dlss] GetUI OutWidth {prev}->{outValue} (full {fullW}x{fullH}, {pct}%, ret={ret})");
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
        foreach (var h in hooks) { try { h.Dispose(); } catch { } }
        hooks.Clear();
        try { Marshal.FreeHGlobal(ptrWidth); Marshal.FreeHGlobal(ptrHeight); } catch { }
        Status = "已卸载";
    }
}
