using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 复刻 DLSSTweaks（winmm.dll）的 GetUI hook，但 hook 在游戏 exe 自导出的 NGX wrapper 层。
///
/// 反汇编 winmm.dll 0x18002F78C 得到 DLSSTweaks 的核心算法：
///   renderW = round( GetUI("Width")  * scalingRatio )
///   renderH = round( GetUI("Height") * scalingRatio )
///   OutWidth/OutHeight 的 GetUI 返回值 -> renderW/renderH
///   DLSS.Get.Dynamic.Max/Min.Render.* -> 同样锁定（min 留 -1 偏移）
///
/// 关键：hook 游戏 exe 导出的 NVSDK_NGX_Parameter_GetUI（RVA 0x205E8C0），
/// 这是所有 NGX 参数读取的统一入口（游戏里 disasm: GetUI -> call [vtable+0x60]）。
/// 相比 hook 虚表函数地址，这个 wrapper 更稳定且能捕获所有参数对象。
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn12";

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetModuleHandleA(string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string lpProcName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetUIDelegate(nint p, nint name, out uint outVal);

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private Hook<GetUIDelegate>? getUIHook;
    private GetUIDelegate? detour;
    private bool scanned, disposed;

    private uint fullW, fullH;
    private int fullResReads, getHits, outWHits, outHHits, dynHits, rewritten;
    private uint lastIn, lastOut;
    private string lastName = "";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> queried = new();

    public string Diagnostics =>
        $"[{Build}] GetUI={getHits} OutW={outWHits} OutH={outHHits} Dyn={dynHits} 改写={rewritten}\n" +
        $"状态: {Status}\n" +
        $"最后: {lastName} {lastIn}->{lastOut} 目标={config.Preset.ScalePercent(config.CustomScalePercent)}%\n" +
        $"全分辨率={fullW}x{fullH} 参数采样: {string.Join(", ", System.Linq.Enumerable.Take(queried.Keys, 10))}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => outWHits > 0 || dynHits > 0;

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

        // 游戏 exe 自导出的 NGX wrapper（反汇编确认 VA 0x14205E8C0）
        var exe = GetModuleHandleA(null);
        var addr = GetProcAddress(exe, "NVSDK_NGX_Parameter_GetUI");
        if (addr == nint.Zero)
        {
            // 兜底：main module base + RVA
            addr = (nint)(Process.GetCurrentProcess().MainModule!.BaseAddress + (nint)0x205E8C0);
        }
        if (addr == nint.Zero) { Status = "找不到 GetUI 导出"; return; }

        try
        {
            detour = GetUIDetour;
            getUIHook = interop.HookFromAddress<GetUIDelegate>(addr, detour);
            getUIHook.Enable();
            Status = $"[{Build}] 已 hook 游戏 GetUI @0x{addr:X}";
            log.Information($"[FF14Dlss {Build}] GetUI wrapper hooked @0x{addr:X}");
        }
        catch (Exception ex)
        {
            Status = $"hook 失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] GetUI wrapper hook 失败");
        }
    }

    private int GetUIDetour(nint p, nint name, out uint outVal)
    {
        Interlocked.Increment(ref getHits);
        var ret = getUIHook!.Original(p, name, out outVal);
        if (ret != 1 || !config.Enabled) return ret;   // Success = 1

        var key = Marshal.PtrToStringAnsi(name) ?? "";
        if (getHits <= 5000 && !string.IsNullOrEmpty(key))
            queried.TryAdd(key, 1);

        bool isOutW = key.Equals("OutWidth", StringComparison.OrdinalIgnoreCase);
        bool isOutH = key.Equals("OutHeight", StringComparison.OrdinalIgnoreCase);
        bool isDynMaxW = key.Equals("DLSS.Get.Dynamic.Max.Render.Width", StringComparison.OrdinalIgnoreCase);
        bool isDynMaxH = key.Equals("DLSS.Get.Dynamic.Max.Render.Height", StringComparison.OrdinalIgnoreCase);
        bool isDynMinW = key.Equals("DLSS.Get.Dynamic.Min.Render.Width", StringComparison.OrdinalIgnoreCase);
        bool isDynMinH = key.Equals("DLSS.Get.Dynamic.Min.Render.Height", StringComparison.OrdinalIgnoreCase);
        if (!isOutW && !isOutH && !isDynMaxW && !isDynMaxH && !isDynMinW && !isDynMinH) return ret;

        // 全分辨率：优先 IGameConfig；同时若正在读 "Width"/"Height" 的 GetUI 值也可用
        if (fullW == 0 || fullH == 0) RefreshFullRes();
        if (fullW == 0 || fullH == 0) return ret;

        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        bool isW = isOutW || isDynMaxW || isDynMinW;
        uint target = (uint)Math.Round((isW ? fullW : fullH) * pct / 100.0);
        if (target == 0) return ret;
        if (isDynMinW || isDynMinH) target = Math.Max(1u, target - 1); // DLSSTweaks min offset = -1

        if (isOutW) Interlocked.Increment(ref outWHits);
        if (isOutH) Interlocked.Increment(ref outHHits);
        if (isDynMaxW || isDynMaxH || isDynMinW || isDynMinH) Interlocked.Increment(ref dynHits);

        lastIn = outVal; lastOut = target; lastName = key;
        if (outVal != target) Interlocked.Increment(ref rewritten);
        outVal = target;
        return ret;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { getUIHook?.Disable(); getUIHook?.Dispose(); } catch { }
        getUIHook = null;
        Status = "已卸载";
    }
}