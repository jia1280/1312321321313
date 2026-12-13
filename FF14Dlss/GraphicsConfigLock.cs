using Dalamud.Game.Config;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 通过游戏原生配置锁定渲染分辨率（3D分辨率品质）。
/// 游戏真正按目标比例渲染，DLSS 自然放大 -> 零闪烁零错位。
/// 附带关闭动态分辨率（DynamicRezoType）、固定启用条件，防止渲染比例随移动/转视角跳变。
/// 全部走 Dalamud 官方 IGameConfig API，零 hook 零外部依赖。
/// </summary>
public sealed class GraphicsConfigLock : IDisposable
{
    public const string Build = "v3.1";

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private int frameCounter;

    // 实时值（每次覆盖，不累积历史）
    private uint curScale, curUpscale, curDynType, curThreshold, curCutscene;
    private bool gotScale;

    public string Status { get; private set; } = "待应用";
    public bool IsActive { get; private set; }

    public string Diagnostics =>
        $"GraphicsRezoScale(3D分辨率品质) = {curScale}%  (目标 {config.Preset.ScalePercent(config.CustomScalePercent)}%)\n" +
        $"GraphicsRezoUpscaleType(画质提升形式) = {curUpscale}  (1=NVIDIA DLSS)\n" +
        $"DynamicRezoType(动态分辨率) = {curDynType}  ({(config.DisableDynamicResolution ? "目标0=关闭" : "保持游戏默认")})\n" +
        $"DynamicRezoThreshold(启用条件) = {curThreshold}  (目标 {config.AlwaysOnThreshold})\n" +
        $"DynamicRezoEnableCutScene = {curCutscene}";

    public GraphicsConfigLock(Configuration config, IGameConfig gameConfig, IPluginLog log)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
    }

    public void OnFrameworkUpdate()
    {
        if (!config.Enabled) { Status = "已禁用（/dlss on 开启）"; IsActive = false; return; }
        if (++frameCounter < config.LockIntervalFrames) return; // 低频重写，防止游戏覆盖
        frameCounter = 0;
        Apply();
    }

    private void Apply()
    {
        var pct = (uint)config.Preset.ScalePercent(config.CustomScalePercent);
        try
        {
            // 1) 3D 分辨率品质 = 目标档位比例
            gameConfig.Set(SystemConfigOption.GraphicsRezoScale, pct);

            // 2) 关闭动态分辨率（防止渲染比例随移动/转视角跳变）
            if (config.DisableDynamicResolution)
                gameConfig.Set(SystemConfigOption.DynamicRezoType, config.DynamicTypeOffValue);

            // 3) 启用条件 = 一直启用（DLSS 常驻）
            if (config.ForceAlwaysOn)
                gameConfig.Set(SystemConfigOption.DynamicRezoThreshold, config.AlwaysOnThreshold);

            // 回读确认（实时刷新诊断）
            gameConfig.TryGet(SystemConfigOption.GraphicsRezoScale, out curScale);
            gameConfig.TryGet(SystemConfigOption.GraphicsRezoUpscaleType, out curUpscale);
            gameConfig.TryGet(SystemConfigOption.DynamicRezoType, out curDynType);
            gameConfig.TryGet(SystemConfigOption.DynamicRezoThreshold, out curThreshold);
            gameConfig.TryGet(SystemConfigOption.DynamicRezoEnableCutScene, out curCutscene);
            gotScale = true;

            Status = $"已锁定 3D分辨率品质={curScale}% (目标{pct}%) 动态={curDynType} 启用条件={curThreshold}";
            IsActive = gotScale && curScale == pct;
        }
        catch (Exception ex)
        {
            Status = $"写入失败: {ex.Message}";
            IsActive = false;
            log.Debug($"[FF14Dlss] GameConfig 写入异常: {ex.Message}");
        }
    }

    public void Dispose() { Status = "已卸载"; IsActive = false; }
}
