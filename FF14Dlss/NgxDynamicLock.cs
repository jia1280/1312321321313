using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 直接改游戏 DRS 状态里的渲染宽高，锁定 DLSS 渲染比例。
///
/// 反汇编依据（ffxiv_dx11.exe，SetupDlss 的调用者 0x140375380-0x14037551C）：
///   mov rax, [rbx+0x48]        ; 0x140375469 —— 64位打包值：低32=渲染宽，高32=渲染高
///   mov [rsp+0x60], rax        ; 存进栈上的 settings 结构（settings+0x30）
///   call SetupDlss(...)        ; SetupDlss 再 SetUI("DLSS.Render.Subrect.Dimensions.Width", ...)
///
/// 关键：settings 只是栈副本，改它不影响纹理；必须改 [rbx+0x48] 这个源。
/// 但 rbx 不在任何函数参数里，只能用汇编桩在读取点就地改写：
///   AsmHook 于 0x140375469 执行前，把 [rbx+0x48]/[rbx+0x4c] 写成目标宽高。
/// 这样游戏与 DLSS 拿到的渲染尺寸完全一致 —— 既不降比例，也不会纹理错位。
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn7";

    // 读取点特征：mov rax,[rbx+48] ; movss [rsp+40],xmm0
    private const string ReadSiteSignature = "48 8B 43 48 F3 0F 11 44 24 40";
    private const long ReadSiteFallbackRva = 0x375469;

    // SetupDlss 入口（备用：改栈副本）
    private const long SetupDlssRva = 0x3784E0;

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;
    private readonly ISigScanner sigScanner;

    private AsmHook? asmHook;
    private nint paramBlock;          // {uint width; uint height;}
    private nint hitCounter;          // 桩执行次数
    private bool scanned, disposed;

    private uint fullW, fullH;
    private int fullResReads, ticks;
    private uint lastW, lastH;
    private nint siteAddr;

    private int ReadHits()
    {
        try { return Marshal.ReadInt32(hitCounter); } catch { return -1; }
    }

    public string Diagnostics =>
        $"[{Build}] 桩执行={ReadHits()} asmHook={(asmHook != null ? "已装" : "未装")} 目标={lastW}x{lastH}\n" +
        $"全分辨率={fullW}x{fullH} (读{fullResReads}次) 档位={config.Preset.ScalePercent(config.CustomScalePercent)}%\n" +
        $"site=0x{siteAddr:X}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => asmHook != null;

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop, ISigScanner sigScanner)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
        this.interop = interop;
        this.sigScanner = sigScanner;
        paramBlock = Marshal.AllocHGlobal(8);
        Marshal.WriteInt32(paramBlock, 0);
        Marshal.WriteInt32(paramBlock + 4, 0);
        hitCounter = Marshal.AllocHGlobal(4);
        Marshal.WriteInt32(hitCounter, 0);
    }

    /// <summary>每帧刷新目标宽高，汇编桩每次都会读这个内存块。</summary>
    public void UpdateTarget()
    {
        if (disposed) return;
        if (fullW == 0 || fullH == 0) RefreshFullRes();
        if (fullW == 0 || fullH == 0) return;
        var pct = config.Preset.ScalePercent(config.CustomScalePercent);
        uint w = (uint)Math.Round(fullW * pct / 100.0);
        uint h = (uint)Math.Round(fullH * pct / 100.0);
        if (w == 0 || h == 0) return;
        if (w != lastW || h != lastH)
        {
            Marshal.WriteInt32(paramBlock, (int)w);
            Marshal.WriteInt32(paramBlock + 4, (int)h);
            lastW = w; lastH = h;
            Interlocked.Increment(ref ticks);
        }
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
        UpdateTarget();
        if (scanned) return;
        scanned = true;

        nint site = 0;
        // 用 Dalamud 的 SigScanner 在全模块内查找（比手抄 51MB 更快更安全）
        try
        {
            if (sigScanner.TryScanText(ReadSiteSignature, out var found) && found != nint.Zero)
                site = found;
        }
        catch (Exception ex) { log.Warning($"[FF14Dlss] 特征码扫描异常: {ex.Message}"); }

        if (site == nint.Zero)
        {
            var baseAddr = Process.GetCurrentProcess().MainModule!.BaseAddress;
            site = (nint)(baseAddr + (nint)ReadSiteFallbackRva);
            log.Warning($"[FF14Dlss] 特征码未命中，使用兜底地址 0x{site:X}");
        }

        try
        {
            var asm = new[]
            {
                "use64",
                "push rax",
                "push rdx",
                // 计数
                $"mov rax, 0x{hitCounter:X}",
                "inc dword ptr [rax]",
                // rax = paramBlock
                $"mov rax, 0x{paramBlock:X}",
                // 宽 -> [rbx+0x48]
                "mov edx, dword ptr [rax]",
                "mov dword ptr [rbx+0x48], edx",
                // 高 -> [rbx+0x4c]
                "mov edx, dword ptr [rax+4]",
                "mov dword ptr [rbx+0x4c], edx",
                "pop rdx",
                "pop rax",
            };
            asmHook = new AsmHook(site, asm, "FF14Dlss.DrsLock", AsmHookBehaviour.ExecuteFirst);
            asmHook.Enable();
            siteAddr = site;
            Status = $"[{Build}] 已注入渲染尺寸改写 @0x{site:X}";
            log.Information($"[FF14Dlss {Build}] AsmHook OK @0x{site:X}");
        }
        catch (Exception ex)
        {
            Status = $"AsmHook 失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] AsmHook 安装失败");
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { asmHook?.Disable(); asmHook?.Dispose(); } catch { }
        asmHook = null;
        try { Marshal.FreeHGlobal(paramBlock); } catch { }
        Status = "已卸载";
    }
}