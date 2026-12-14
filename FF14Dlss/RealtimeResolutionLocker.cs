using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 实时渲染分辨率锁定器（纯内存写入，不 hook 任何代码，不崩游戏）。
///
/// 逆向结论（ffxiv_dx11.exe，RVA 基于 0x7FF739770000 模块基址）：
///   1. [RVA 0x28FDF10] 是全局指针，指向"渲染上下文" CTX。
///   2. CTX+0x428 是当前渲染宽，CTX+0x42C 是高（uint32）。
///   3. CTX+0x702 是游戏 DRS 计算用的"目标渲染高度"(uint16) —— 游戏内部自己从它
///      算出宽高比并更新纹理，所以写它不会错位（直接写 CTX+0x428 会导致放大缩小）。
///   4. 每帧 DRS 会把 CTX+0x702 改小（移动/转视角时），所以需要在每帧回调里
///      持续把 CTX+0x702 写回目标高度来锁住渲染分辨率。
///   5. 目标高度 = round(输出高度 × 比例)。输出高度从 CTX+0x42C 对应满分辨率读，
///      即 1440。百分比 50~100 对应游戏允许范围。
/// </summary>
public sealed class RealtimeResolutionLocker : IDisposable
{
    // RVA（相对 ffxiv_dx11.exe 模块基址，重启不变，只要游戏版本不更新）
    private const int RvaCtxPtr = 0x28FDF10;      // 全局指针 → CTX
    private const int OffCtxRenderW = 0x428;       // CTX+0x428 = 渲染宽 (uint32)
    private const int OffCtxRenderH = 0x42C;       // CTX+0x42C = 渲染高 (uint32)
    private const int OffCtxTargetH = 0x702;       // CTX+0x702 = DRS 目标渲染高 (uint16)
    private const int OffCtxFullW = 0x704;         // CTX+0x704 = 输出宽 (uint16) (满分辨率)

    private readonly IPluginLog log;
    private readonly IFramework framework;
    private readonly Configuration config;

    private IntPtr hProcess = IntPtr.Zero;
    private IntPtr ctxPtr = IntPtr.Zero;
    private int lastLockedH = -1;
    private bool warnedNoCtx;

    public bool IsReady => ctxPtr != IntPtr.Zero;
    public string Status { get; private set; } = "未启动";
    public int LastTargetHeight => lastLockedH;

    public RealtimeResolutionLocker(IPluginLog log, IFramework framework, Configuration config)
    {
        this.log = log;
        this.framework = framework;
        this.config = config;
        framework.Update += OnUpdate;
    }

    /// <summary>每帧回调：确保 CTX 指针有效，并把目标渲染高写回。</summary>
    private void OnUpdate(IFramework fw)
    {
        if (!config.Enabled) { Status = "已关闭"; return; }
        if (!EnsureProcessAndCtx()) return;

        // 当前游戏状态：满分辨率高（输出高）
        if (!TryReadU16(ctxPtr + OffCtxFullW, out ushort fullH) || fullH < 480 || fullH > 4320)
        {
            // 部分状态下 +0x704 也存 2560 不匹配，回退用屏幕高 1440 近似
            fullH = 1440;
        }

        int pct = config.Preset.ScalePercent(config.CustomScalePercent);
        int targetH = (int)Math.Round(fullH * (pct / 100.0), MidpointRounding.AwayFromZero);
        if (targetH < 360) targetH = 360;
        if (targetH > fullH) targetH = fullH;

        // 写入目标渲染高（uint16）
        WriteU16(ctxPtr + OffCtxTargetH, (ushort)targetH);
        lastLockedH = targetH;
        Status = $"已锁定 {pct}%（目标高 {targetH}）";
    }

    private readonly int currentPid = Environment.ProcessId;

    private bool EnsureProcessAndCtx()
    {
        if (ctxPtr != IntPtr.Zero) return true;
        if (hProcess == IntPtr.Zero)
        {
            hProcess = OpenProcess(PROCESS_ALL, false, currentPid);
            if (hProcess == IntPtr.Zero) { Status = "OpenProcess 失败"; return false; }
        }
        // 模块基址
        IntPtr modBase = GetModuleHandle("ffxiv_dx11.exe");
        if (modBase == IntPtr.Zero)
        {
            // 当前进程就是游戏进程，基址取 main module
            modBase = GetModuleHandle(null);
        }
        if (modBase == IntPtr.Zero) { Status = "获取模块基址失败"; return false; }

        IntPtr globalPtr = modBase + RvaCtxPtr;
        if (!TryReadPtr(globalPtr, out IntPtr p) || p == IntPtr.Zero)
        {
            // 游戏还没初始化好
            if (!warnedNoCtx) { log.Debug("[FF14Dlss] CTX 指针暂未就绪"); warnedNoCtx = true; }
            Status = "等待游戏初始化…";
            return false;
        }
        ctxPtr = p;
        log.Information($"[FF14Dlss] 渲染上下文 CTX = 0x{p.ToInt64():X}");
        return true;
    }

    private bool TryReadPtr(IntPtr addr, out IntPtr val)
    {
        val = IntPtr.Zero;
        if (!TryReadBytes(addr, 8, out byte[] buf)) return false;
        val = (IntPtr)BitConverter.ToInt64(buf, 0);
        return true;
    }

    private bool TryReadU16(IntPtr addr, out ushort val)
    {
        val = 0;
        if (!TryReadBytes(addr, 2, out byte[] buf)) return false;
        val = BitConverter.ToUInt16(buf, 0);
        return true;
    }

    private bool TryReadBytes(IntPtr addr, int size, out byte[] buf)
    {
        buf = new byte[size];
        if (!ReadProcessMemory(hProcess, addr, buf, size, out _)) return false;
        return true;
    }

    private bool WriteU16(IntPtr addr, ushort val)
    {
        byte[] buf = BitConverter.GetBytes(val);
        return WriteProcessMemory(hProcess, addr, buf, 2, out _);
    }

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        if (hProcess != IntPtr.Zero) { CloseHandle(hProcess); hProcess = IntPtr.Zero; }
        ctxPtr = IntPtr.Zero;
    }

    // ===== P/Invoke =====
    private const uint PROCESS_ALL = 0x1F0FFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBase, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBase, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
