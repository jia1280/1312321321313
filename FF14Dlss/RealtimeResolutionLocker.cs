using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 实时渲染分辨率锁定器（纯内存写入，不 hook 任何代码，不崩游戏）。
///
/// 逆向结论（ffxiv_dx11.exe 模块基址固定 RVA）：
///   - [RVA 0x28FDF10] 是全局指针，指向"渲染上下文" CTX
///   - CTX+0x702 = 游戏 DRS 计算用的"目标渲染高度"(uint16)，游戏内部自己会从它
///     按宽高比计算出渲染尺寸并更新纹理，所以只写它不会错位/放大缩小
///   - CTX+0x704 = 输出高（满分辨率 1440，uint16）
///   - 每帧 DRS 会把 CTX+0x702 改小（移动/转视角时），所以每帧回调里持续写回目标高度
///
/// 性能注意：游戏启动/进图初期正在建渲染目标 + 编译着色器，此时每帧强写会干扰初始化
/// 造成卡顿。因此插件启用后延迟 STARTUP_DELAY_MS 再开始写入，且写入前先读、值相同就跳过。
/// </summary>
public sealed class RealtimeResolutionLocker : IDisposable
{
    public const string Build = "v3.1";

    private const int RvaCtxPtr = 0x28FDF10;
    private const int OffCtxTargetH = 0x702;   // DRS 目标渲染高 (u16)  ← 核心写入点
    private const int OffCtxOutH = 0x704;      // 输出高/满分辨率高 (u16)

    // 启动延迟：避开游戏进图初期的高负载阶段（毫秒）
    private const int STARTUP_DELAY_MS = 5000;
    // 两次写入之间的最小间隔（毫秒）。DRS 变化没那么快，20Hz 足够锁住，进一步降低开销。
    private const int WRITE_INTERVAL_MS = 50;

    private readonly IPluginLog log;
    private readonly IFramework framework;
    private readonly Configuration config;

    private IntPtr hProcess = IntPtr.Zero;
    private IntPtr ctxPtr = IntPtr.Zero;
    private int lastTargetH = -1;
    private bool warnedNoCtx;
    private long startTicks;
    private long lastWriteTicks;
    private string status = "等待初始化…";
    private bool lastEnabled;

    // 复用的缓冲区，避免每帧分配 byte[] 造成 GC 压力
    private readonly byte[] readBuf = new byte[2];
    private readonly byte[] writeBuf = new byte[2];

    public bool IsReady => ctxPtr != IntPtr.Zero;
    public string Status => status;
    public int LastTargetHeight => lastTargetH;

    public RealtimeResolutionLocker(IPluginLog log, IFramework framework, Configuration config)
    {
        this.log = log;
        this.framework = framework;
        this.config = config;
        startTicks = Environment.TickCount64;
        framework.Update += OnUpdate;
    }

    /// <summary>关闭开关或切换时重置状态。</summary>
    public void Reset()
    {
        lastTargetH = -1;
        lastEnabled = false;
        startTicks = Environment.TickCount64;  // 重新计时，再给游戏一点缓冲
        lastWriteTicks = 0;
        SetStatus(config.Enabled ? "已重置，等待缓冲…" : "已关闭（恢复游戏原生动态分辨率）");
    }

    private void OnUpdate(IFramework fw)
    {
        if (!config.Enabled)
        {
            if (lastEnabled || lastTargetH != -1) { lastTargetH = -1; lastEnabled = false; }
            SetStatus("已关闭（恢复游戏原生动态分辨率）");
            return;
        }

        long now = Environment.TickCount64;

        // 启动/重置后延迟一段时间再介入，避开游戏初始化高负载期
        if (now - startTicks < STARTUP_DELAY_MS)
        {
            SetStatus("启动缓冲中…（避开游戏初始化）");
            return;
        }

        // 限制写入频率：20Hz 足够锁住 DRS，避免每帧跨进程 API 调用
        if (now - lastWriteTicks < WRITE_INTERVAL_MS) return;
        lastWriteTicks = now;

        if (!EnsureCtx()) return;

        // 读输出高（满分辨率高，如 1440）
        if (!TryReadU16(ctxPtr + OffCtxOutH, out ushort fullH) || fullH < 480 || fullH > 4320)
            fullH = 1440;

        int pct = config.Preset.ScalePercent(config.CustomScalePercent);
        int targetH = (int)Math.Round(fullH * (pct / 100.0), MidpointRounding.AwayFromZero);
        if (targetH < 360) targetH = 360;
        if (targetH > fullH) targetH = fullH;

        IntPtr targetAddr = ctxPtr + OffCtxTargetH;

        // 先读当前值，相同就跳过写入（游戏没改时省掉一次 WriteProcessMemory）
        if (TryReadU16(targetAddr, out ushort cur) && cur == targetH)
        {
            lastTargetH = targetH;
            lastEnabled = true;
            SetStatus($"已锁定 {pct}%（目标渲染高 {targetH}）");
            return;
        }

        WriteU16(targetAddr, (ushort)targetH);
        lastTargetH = targetH;
        lastEnabled = true;
        SetStatus($"已锁定 {pct}%（目标渲染高 {targetH}）");
    }

    private void SetStatus(string s)
    {
        if (status != s) status = s;  // 只在内容变化时更新，避免每帧拼字符串
    }

    private bool EnsureCtx()
    {
        if (ctxPtr != IntPtr.Zero) return true;
        if (hProcess == IntPtr.Zero)
        {
            hProcess = OpenProcess(PROCESS_ALL, false, Environment.ProcessId);
            if (hProcess == IntPtr.Zero) { SetStatus("OpenProcess 失败"); return false; }
        }
        IntPtr modBase = GetModuleHandle("ffxiv_dx11.exe");
        if (modBase == IntPtr.Zero) modBase = GetModuleHandle(null);
        if (modBase == IntPtr.Zero) { SetStatus("获取模块基址失败"); return false; }

        if (!TryReadPtr(modBase + RvaCtxPtr, out IntPtr p) || p == IntPtr.Zero)
        {
            if (!warnedNoCtx) { log.Debug("[FF14Dlss] CTX 指针尚未就绪，等待游戏初始化…"); warnedNoCtx = true; }
            SetStatus("等待游戏初始化…");
            return false;
        }
        ctxPtr = p;
        log.Information($"[FF14Dlss] 渲染上下文 CTX = 0x{p.ToInt64():X}");
        return true;
    }

    // ===== 内存读写封装（复用缓冲，零分配）=====
    private bool TryReadPtr(IntPtr addr, out IntPtr val)
    {
        val = IntPtr.Zero;
        Span<byte> buf = stackalloc byte[8];
        if (!ReadProcessMemory(hProcess, addr, ref MemoryMarshal.GetReference(buf), 8, out _)) return false;
        val = (IntPtr)BitConverter.ToInt64(buf);
        return true;
    }

    private bool TryReadU16(IntPtr addr, out ushort val)
    {
        val = 0;
        if (!ReadProcessMemory(hProcess, addr, ref readBuf[0], 2, out _)) return false;
        val = BitConverter.ToUInt16(readBuf, 0);
        return true;
    }

    private bool WriteU16(IntPtr addr, ushort val)
    {
        writeBuf[0] = (byte)(val & 0xFF);
        writeBuf[1] = (byte)(val >> 8);
        return WriteProcessMemory(hProcess, addr, ref writeBuf[0], 2, out _);
    }

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        if (hProcess != IntPtr.Zero) { CloseHandle(hProcess); hProcess = IntPtr.Zero; }
        ctxPtr = IntPtr.Zero;
    }

    // ===== P/Invoke（byte& 重载，避免数组分配）=====
    private const uint PROCESS_ALL = 0x1F0FFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll", EntryPoint = "ReadProcessMemory", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBase, ref byte lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll", EntryPoint = "WriteProcessMemory", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBase, ref byte lpBuffer, int nSize, out IntPtr lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", EntryPoint = "ReadProcessMemory", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBase, byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
