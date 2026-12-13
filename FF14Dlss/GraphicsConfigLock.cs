using Dalamud.Game.Config;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 通过游戏原生配置锁定渲染分辨率（3D分辨率品质）。
///
/// 为什么不用 NGX hook：FF14 + DLSS4 显式 subrect 体系下，改 NGX 的 OutWidth/subrect
/// 只会改"DLSS 读取的渲染区域描述"，但游戏实际渲染的纹理仍是全尺寸，两者不匹配 -> 局部放大 + 闪烁。
/// 唯一物理正确的做法：让游戏自己按目标比例渲染，DLSS 自然放大。这正是 GraphicsRezoScale 的语义。
///
/// 所有操作走 Dalamud 官方 IGameConfig API，零外部依赖，零 hook，零闪烁。
/// </summary>
public sealed class GraphicsConfigLock : IDisposable
{
    public const string Build = "v3.0";

    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private int frameCounter;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> observed = new();

    public string Status { get; private set; } = "待应用";
    public bool IsActive { get; private set; }

    public string Diagnostics
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in observed.Keys)
                sb.AppendLine(kv);
            return sb.ToString();
        }
    }

    public GraphicsConfigLock(Configuration config, IGameConfig gameConfig, IPluginLog log)
    {
        this.config = config;
        this.gameConfig = gameConfig;
        this.log = log;
    }

    public void OnFrameworkUpdate()
    {
        if (!config.Enabled) { Status = "已禁用（/dlss on 开启）"; IsActive = false; return; }

        // 低频写入：每 30 帧一次，防止游戏覆盖，又不影响性能
        if (++frameCounter < 30) return;
        frameCounter = 0;
        Apply();
    }

    private void Apply()
    {
        var pct = (uint)config.Preset.ScalePercent(config.CustomScalePercent);
        try
        {
            // 1) 锁定 3D 分辨率品质 = 目标档位比例
            gameConfig.Set(SystemConfigOption.GraphicsRezoScale, pct);

            // 2) 读取回显，确认游戏接受
            uint rezo = 0;
            bool got = gameConfig.TryGet(SystemConfigOption.GraphicsRezoScale, out rezo);

            // 3) 诊断：记录相关配置项的实时值
            Record(SystemConfigOption.GraphicsRezoScale, "GraphicsRezoScale(3D分辨率品质)");
            Record(SystemConfigOption.GraphicsRezoUpscaleType, "GraphicsRezoUpscaleType(画质提升形式)");
            Record(SystemConfigOption.DynamicRezoThreshold, "DynamicRezoThreshold(启用条件)");
            Record(SystemConfigOption.DynamicRezoType, "DynamicRezoType(动态类型)");
            Record(SystemConfigOption.DynamicRezoEnableCutScene, "DynamicRezoEnableCutScene");

            Status = got
                ? $"已锁定 3D分辨率品质={rezo}%（目标 {pct}%）"
                : $"已写入 {pct}%（回读失败）";
            IsActive = got && rezo == pct;
        }
        catch (Exception ex)
        {
            Status = $"写入失败: {ex.Message}";
            IsActive = false;
            log.Debug($"[FF14Dlss] GameConfig 写入异常: {ex.Message}");
        }
    }

    private void Record(SystemConfigOption opt, string label)
    {
        try
        {
            if (gameConfig.TryGet(opt, out uint v)) observed[$"{label} = {v}"] = v.ToString();
            else if (gameConfig.TryGet(opt, out float f)) observed[$"{label} = {f}"] = f.ToString();
        }
        catch { }
    }

    public void Dispose() { Status = "已卸载"; IsActive = false; }
}
