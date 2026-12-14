using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 实时渲染分辨率锁定器（纯内存写入，不 hook 任何代码，不崩游戏）。
///
/// 逆向结论（ffxiv_dx11.exe 模块基址固定 RVA）：
///   - [RVA 0x28FDF10] 是全局指针，指向"渲染上下文" CTX
///   - CTX+0x428 = 当前渲染宽 (uint32)，CTX+0x42C = 当前渲染高 (uint32)
///   - CTX+0x702 = 游戏 DRS 计算用的"目标渲染高度"(uint16)，游戏内部自己会从它
///     按宽高比计算出 CTX+0x428 并更新纹理，所以只写它不会错位/放大缩小
///   - CTX+0x704 = 输出高（满分辨率 1440，uint16）
///   - 每帧 DRS 会把 CTX+0x702 改小（移动/转视角时），所以每帧回调里持续写回目标高度
///
/// 目标高度 = round(输出高 × 比例%)。比例 50~100 对应游戏允许的档位范围。
/// </summary>
public sealed class RealtimeResolutionLocker : IDisposable
{
    public const string Build = "v3.0";

    // RVA（相对 ffxiv_dx11.exe 模块基址，重启不变；游戏版本更新后需重查）
    private const int RvaCtxPtr = 0x28FDF10;
    private const int OffCtxRenderW = 0x428;   // 渲染宽 (u32)
    private const int OffCtxRenderH = 0x42C;   // 渲染高 (u32)
    private const int OffCtxTargetH = 0x702;   // DRS 目标渲染高 (u16)  ← 核心写入点
    private const int OffCtxOutH = 0x704;      // 输出高/满分辨率高 (u16)

    private readonly IPluginLog log;
    private readonly IFramework framework;
    private readonly Configuration config;

    private IntPtr hProcess = IntPtr.Zero;
    private IntPtr ctxPtr = IntPtr.Zero;
    private int lastTargetH = -1;
    private bool warnedNoCtx;
    private bool lastEnabled;

    public bool IsReady => ctxPtr != IntPtr.Zero;
    public string Status { get; private set; } = "等待初始化…";
    public int LastTargetHeight => lastTargetH;

    public RealtimeResolutionLocker(IPluginLog log, IFramework framework, Configuration config)
    {
        this.log = log;
        this.framework = framework;
        this.config = config;
        framework.Update += OnUpdate;
    }

    /// <summary>关闭开关或切换时重置状态（不写内存，等下一帧天然恢复 DRS 行为）。</summary>
    public void Reset()
    {
        lastTargetH = -1;
        lastEnabled = false;
        Status = config.Enabled ? "已重置，等待下一帧…" : "已关闭（恢复游戏原生动态分辨率）";
    }

    private void OnUpdate(IFramework fw)
    {
        if (!config.Enabled)
        {
            if (lastEnabled || lastTargetH != -1) { lastTargetH = -1; lastEnabled = false; }
            Status = "已关闭（恢复游戏原生动态分辨率）";
            return;
        }

        if (!EnsureCtx()) return;

        // 读输出高（满分辨率高，如 1440）
        if (!TryReadU16(ctxPtr + OffCtxOutH, out ushort fullH) || fullH < 480 || fullH > 4320)
            fullH = 1440;

        int pct = config.Preset.ScalePercent(config.CustomScalePercent);
        int targetH = (int)Math.Round(fullH * (pct / 100.0), MidpointRounding.AwayFromZero);
        if (targetH < 360) targetH = 360;
        if (targetH > fullH) targetH = fullH;

        // 每帧写回 DRS 目标高（游戏自己算宽高比并更新纹理，不会错位）
        WriteU16(ctxPtr + OffCtxTargetH, (ushort)targetH);
        lastTargetH = targetH;
        lastEnabled = true;
        Status = $"已锁定 {pct}%（目标渲染高 {targetH}，输出高 {fullH}）";
    }

    private bool EnsureCtx()
    {
        if (ctxPtr != IntPtr.Zero) return true;
        if (hProcess == IntPtr.Zero)
        {
            hProcess = OpenProcess(PROCESS_ALL, false, Environment.ProcessId);
            if (hProcess == IntPtr.Zero) { Status = "OpenProcess 失败"; return false; }
        }
        IntPtr modBase = GetModuleHandle("ffxiv_dx11.exe");
        if (modBase == IntPtr.Zero) modBase = GetModuleHandle(null);
        if (modBase == IntPtr.Zero) { Status = "获取模块基址失败"; return false; }

        if (!TryReadPtr(modBase + RvaCtxPtr, out IntPtr p) || p == IntPtr.Zero)
        {
            if (!warnedNoCtx) { log.Debug("[FF14Dlss] CTX 指针尚未就绪，等待游戏初始化…"); warnedNoCtx = true; }
            Status = "等待游戏初始化…";
            return false;
        }
        ctxPtr = p;
        log.Information($"[FF14Dlss] 渲染上下文 CTX = 0x{p.ToInt64():X}");
        return true;
    }

    // ===== 内存读写封装 =====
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
        return ReadProcessMemory(hProcess, addr, buf, size, out _);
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
