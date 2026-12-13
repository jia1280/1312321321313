using Dalamud.Configuration;

namespace FF14Dlss;

/// <summary>插件配置，由 Dalamud 自动序列化到 pluginConfigs/FF14Dlss.json。</summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 2;

    /// <summary>是否启用接管，关闭后完全不干预游戏配置。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>选中的档位。</summary>
    public DlssPreset Preset { get; set; } = DlssPreset.Balanced;

    /// <summary>自定义渲染比例（50~100），仅 Preset=Custom 生效。</summary>
    public int CustomScalePercent { get; set; } = 58;

    /// <summary>关闭动态分辨率：固定渲染比例，不随移动/转视角跳变。</summary>
    public bool DisableDynamicResolution { get; set; } = true;

    /// <summary>DynamicRezoType 关闭值。FF14: 0=关闭动态, 1=开启动态。</summary>
    public uint DynamicTypeOffValue { get; set; } = 0;

    /// <summary>固定启用条件为“始终”，让 DLSS 常驻。FF14 DynamicRezoThreshold。</summary>
    public bool ForceAlwaysOn { get; set; } = true;

    /// <summary>“始终启用”对应的阈值。0=一直启用（你截图里选的就是这个）。</summary>
    public uint AlwaysOnThreshold { get; set; } = 0;

    /// <summary>锁定循环间隔（帧），越小越不容易被游戏覆盖，但太频繁影响性能。</summary>
    public int LockIntervalFrames { get; set; } = 10;

    /// <summary>详细日志（写入 /xllog，调试用）。</summary>
    public bool VerboseLog { get; set; } = false;
}

/// <summary>档位 → 渲染比例。FF14 的 3D 分辨率品质下限是 50%，故去掉超级性能(33%)。</summary>
public enum DlssPreset
{
    Performance = 0,      // 50%  (游戏下限)
    Balanced = 1,         // 58%
    Quality = 2,          // 67%
    UltraQuality = 3,     // 77%
    DLAA = 4,             // 100%
    Custom = 5,
}

public static class PresetExtensions
{
    /// <summary>每轴渲染比例百分比 = GraphicsRezoScale。</summary>
    public static int ScalePercent(this DlssPreset preset, int custom) => preset switch
    {
        DlssPreset.Performance => 50,
        DlssPreset.Balanced => 58,
        DlssPreset.Quality => 67,
        DlssPreset.UltraQuality => 77,
        DlssPreset.DLAA => 100,
        _ => Math.Clamp(custom, 50, 100), // 游戏下限 50%
    };

    public static string DisplayName(this DlssPreset preset) => preset switch
    {
        DlssPreset.Performance => "性能 (50%，游戏下限)",
        DlssPreset.Balanced => "平衡 (58%)",
        DlssPreset.Quality => "质量 (67%)",
        DlssPreset.UltraQuality => "超高画质 (77%)",
        DlssPreset.DLAA => "原生/DLAA (100%)",
        _ => "自定义",
    };
}
