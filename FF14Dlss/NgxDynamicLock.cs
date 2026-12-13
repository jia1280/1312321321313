using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 直接改游戏“渲染设置结构体”里的渲染宽高，从源头锁定 DLSS 渲染比例。
///
/// 反汇编依据（ffxiv_dx11.exe，函数 0x1403784E0 - 0x140378A01，每帧执行）：
///   void __fastcall SetupDlss(a1=rcx, a2=rdx, ngxParams=r8, settings=r9)
///   ...
///   mov r8d, [r9+0x30]  ->  SetUI("DLSS.Render.Subrect.Dimensions.Width",  [r9+0x30])
///   mov r8d, [r9+0x34]  ->  SetUI("DLSS.Render.Subrect.Dimensions.Height", [r9+0x34])
///
/// 所以 r9+0x30 / r9+0x34 就是游戏自己认定的当前渲染分辨率。
/// 在函数入口把这两个字段改成 真实分辨率×档位比例，游戏与 DLSS 拿到的尺寸完全一致，
/// 既锁死比例（DRS 每帧写回的值被我们覆盖），又不会出现纹理错位导致的放大/缩小。
///
/// 特征码锚定，游戏小版本更新后若偏移变化，可改 CodeSignature。
/// </summary>
public sealed class NgxDynamicLock : IDisposable
{
    public const string Build = "dyn6";

    // 函数入口特征：mov [rsp+8],rbx; mov [rsp+10h],rbp; mov [rsp+18h],rsi; push rdi; sub rsp,40h; mov rbx,r8
    private const string CodeSignature = "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 40 49 8B D8";
    // 该版本实测地址（特征码找不到时兜底）
    private const long FallbackOffset = 0x3784E0;

    private const int OffWidth = 0x30;
    private const int OffHeight = 0x34;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetupDlssDelegate(nint a1, nint a2, nint ngxParams, nint settings);

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly IGameInteropProvider interop;

    private Hook<SetupDlssDelegate>? hook;
    private SetupDlssDelegate? detour;
    private bool scanned, disposed;

    private uint fullW, fullH;
    private int fullResReads;
    private int calls, writes;
    private uint lastW, lastH;

    public string Diagnostics =>
        $"[{Build}] 函数调用={calls} 改写次数={writes} hook={(hook != null ? "已装" : "未装")}\n" +
        $"全分辨率={fullW}x{fullH} (读{fullResReads}次) 目标={config.Preset.ScalePercent(config.CustomScalePercent)}%\n" +
        $"最近写入尺寸={lastW}x{lastH}";

    public string Status { get; private set; } = "未安装";
    public bool IsActive => hook != null && writes > 0;

    public NgxDynamicLock(Configuration config, IGameConfig gameConfig, IPluginLog log, IGameInteropProvider interop)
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

        detour = Detour;
        try
        {
            hook = interop.HookFromSignature<SetupDlssDelegate>(CodeSignature, detour);
            hook.Enable();
            Status = $"[{Build}] 已挂钩渲染设置函数（特征码）";
            log.Information($"[FF14Dlss {Build}] hook OK via signature");
            return;
        }
        catch (Exception ex) { log.Warning($"[FF14Dlss] 特征码失败: {ex.Message}，试兜底地址"); }

        try
        {
            var addr = (nint)(Process.GetCurrentProcess().MainModule!.BaseAddress + (nint)FallbackOffset);
            hook = interop.HookFromAddress<SetupDlssDelegate>(addr, detour);
            hook.Enable();
            Status = $"[{Build}] 已挂钩（兜底地址 0x{addr:X}）";
            log.Information($"[FF14Dlss {Build}] hook OK via fallback 0x{addr:X}");
        }
        catch (Exception ex)
        {
            Status = $"hook 失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] hook 渲染设置函数失败");
        }
    }

    private void Detour(nint a1, nint a2, nint ngxParams, nint settings)
    {
        Interlocked.Increment(ref calls);
        if (config.Enabled && settings != 0 && fullW > 0 && fullH > 0)
        {
            unsafe
            {
                var pct = config.Preset.ScalePercent(config.CustomScalePercent);
                uint w = (uint)Math.Round(fullW * pct / 100.0);
                uint h = (uint)Math.Round(fullH * pct / 100.0);
                if (w > 0 && h > 0)
                {
                    var pw = (uint*)(settings + OffWidth);
                    var ph = (uint*)(settings + OffHeight);
                    if (*pw != w || *ph != h)
                    {
                        *pw = w;
                        *ph = h;
                        Interlocked.Increment(ref writes);
                        lastW = w; lastH = h;
                    }
                }
            }
        }
        hook!.Original(a1, a2, ngxParams, settings);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { hook?.Disable(); hook?.Dispose(); } catch { }
        hook = null;
        Status = "已卸载";
    }
}