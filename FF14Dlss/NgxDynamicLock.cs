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
    public const string Build = "dyn10";
    // true = 只读诊断（不写 [rbx+0x48]），用来确认游戏原值与画面是否正常
    private const bool DiagnosticOnly = true;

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
    nint rbxSlot;                     // 保存游戏每帧的 rbx（DRS 状态对象）
    private bool scanned, disposed;

    private uint fullW, fullH;
    private int fullResReads, ticks;
    private uint lastW, lastH;
    private nint siteAddr;

    private int ReadHits()
    {
        return 0;
    }

    private string Probe()
    {
        var rbx = rbxSlot == nint.Zero ? nint.Zero : Marshal.ReadIntPtr(rbxSlot);
        if (rbx == nint.Zero) return "rbx 尚未捕获";
        try
        {
            ulong v40 = (ulong)Marshal.ReadInt64(rbx + 0x40);
            ulong v48 = (ulong)Marshal.ReadInt64(rbx + 0x48);
            uint f28 = (uint)Marshal.ReadInt32(rbx + 0x28);
            uint f2c = (uint)Marshal.ReadInt32(rbx + 0x2c);
            return $"rbx=0x{rbx:X}\n  +0x40={(uint)(v40 & 0xFFFFFFFF)}x{(uint)(v40 >> 32)}\n  +0x48={(uint)(v48 & 0xFFFFFFFF)}x{(uint)(v48 >> 32)}\n  +0x28={BitConverter.Int32BitsToSingle((int)f28):F3} +0x2c={BitConverter.Int32BitsToSingle((int)f2c):F3}";
        }
        catch (Exception ex) { return "probe err: " + ex.Message; }
    }

    public string Diagnostics =>
        $"[{Build}] hook={(asmHook != null ? "已装" : "未装")} 模式={(DiagnosticOnly ? "只读诊断" : "改写")} site=0x{siteAddr:X}\n" +
        $"状态: {Status}\n" +
        $"目标档位={config.Preset.ScalePercent(config.CustomScalePercent)}% 全分辨率={fullW}x{fullH}\n" +
        $"游戏结构体: {Probe()}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => asmHook != null;

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop, ISigScanner sigScanner)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
        this.interop = interop;
        this.sigScanner = sigScanner;
        paramBlock = Marshal.AllocHGlobal(16);
        Marshal.WriteInt32(paramBlock, 0);
        Marshal.WriteInt32(paramBlock + 4, 0);
        rbxSlot = Marshal.AllocHGlobal(8);
        Marshal.WriteIntPtr(rbxSlot, nint.Zero);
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
            if (!DiagnosticOnly)
            {
                Marshal.WriteInt32(paramBlock, (int)w);
                Marshal.WriteInt32(paramBlock + 4, (int)h);
            }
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
            // 直接构造机器码，避开 FASM 语法解析：
            //   push rax / push rdx
            //   mov rax, imm64(paramBlock)
            //   mov edx, [rax]      ; width
            //   mov [rbx+0x48], edx
            //   mov edx, [rax+4]    ; height
            //   mov [rbx+0x4c], edx
            //   pop rdx / pop rax
            var code = new List<byte>
            {
                0x50,             // push rax
                0x52,             // push rdx
                0x48, 0xB8,       // mov rax, imm64 = rbxSlot
            };
            code.AddRange(BitConverter.GetBytes((long)rbxSlot));
            code.AddRange(new byte[]
            {
                0x48, 0x89, 0x18,       // mov [rax], rbx   (保存 rbx)
                0x48, 0xB8,             // mov rax, imm64 = paramBlock
            });
            code.AddRange(BitConverter.GetBytes((long)paramBlock));
            code.AddRange(new byte[]
            {
                0x8B, 0x10,             // mov edx, [rax]
                0x85, 0xD2,             // test edx, edx
                0x74, 0x09,             // jz +9  (跳过 3 条写指令)
                0x89, 0x53, 0x48,       // mov [rbx+0x48], edx
                0x8B, 0x50, 0x04,       // mov edx, [rax+4]
                0x89, 0x53, 0x4C,       // mov [rbx+0x4c], edx
                // jz 跳到这里
                0x5A,                   // pop rdx
                0x58,                   // pop rax
            });

            asmHook = new AsmHook(site, code.ToArray(), "FF14Dlss.DrsLock", AsmHookBehaviour.ExecuteFirst);
            asmHook.Enable();
            siteAddr = site;
            Status = $"[{Build}] 已注入渲染尺寸改写 @0x{site:X}";
            log.Information($"[FF14Dlss {Build}] AsmHook OK @0x{site:X} bytes={code.Count}");
        }
        catch (Exception ex)
        {
            Status = $"AsmHook 失败: {ex.GetType().Name}: {ex.Message}";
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