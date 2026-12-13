using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace FF14Dlss.Windows;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private static readonly string[] PresetNames =
    {
        "性能 (50%，游戏下限)", "平衡 (58%)", "质量 (67%)", "超高画质 (77%)", "原生/DLAA (100%)", "自定义",
    };

    public MainWindow(Plugin plugin) : base("FF14 DLSS 控制器", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new System.Numerics.Vector2(430, 300),
            MaximumSize = new System.Numerics.Vector2(600, 800),
        };
    }

    public override void Draw()
    {
        var cfg = plugin.Configuration;

        ImGui.TextColored(new System.Numerics.Vector4(0.4f, 0.8f, 1f, 1f), $"FF14 DLSS 档位控制器  [{GraphicsConfigLock.Build}]");
        ImGui.Separator();
        ImGui.TextWrapped("通过游戏原生配置锁定 3D 分辨率品质，实现游戏内缺少的 性能/平衡/质量 档位。游戏真正按目标比例渲染，DLSS 自然放大，零闪烁零错位。");
        ImGui.Spacing();

        // 状态
        var statusColor = plugin.Locker.IsActive
            ? new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f)
            : new System.Numerics.Vector4(1f, 0.7f, 0.3f, 1f);
        ImGui.TextColored(statusColor, $"状态: {plugin.Locker.Status}");
        ImGui.Text($"总开关: {(cfg.Enabled ? "开启" : "关闭")}  (/dlss on / /dlss off)");
        ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 1f), $"档位比例: {cfg.Preset.ScalePercent(cfg.CustomScalePercent)}%");
        ImGui.TextWrapped(plugin.Locker.Diagnostics);
        ImGui.Separator();
        ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.8f, 1f, 1f), "DLSS 内部动态范围锁定：");
        ImGui.TextWrapped(plugin.DynamicLock.Diagnostics);
        ImGui.Spacing();

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox("启用 DLSS 接管", ref enabled))
        {
            cfg.Enabled = enabled;
            plugin.Save();
        }

        ImGui.Separator();
        ImGui.Text("选择 DLSS 档位：");
        var preset = (int)cfg.Preset;
        if (ImGui.Combo("档位##preset", ref preset, PresetNames, PresetNames.Length))
        {
            plugin.ApplyPreset((DlssPreset)preset);
        }
        ImGui.TextColored(new System.Numerics.Vector4(0.8f, 0.8f, 0.8f, 1f),
            $"当前渲染比例: {cfg.Preset.ScalePercent(cfg.CustomScalePercent)}% 每轴（面积约 {cfg.Preset.ScalePercent(cfg.CustomScalePercent) * cfg.Preset.ScalePercent(cfg.CustomScalePercent) / 100f:F0}%）");

        if (cfg.Preset == DlssPreset.Custom)
        {
            var pct = cfg.CustomScalePercent;
            if (ImGui.SliderInt("自定义比例 %", ref pct, 50, 100))
            {
                cfg.CustomScalePercent = pct;
                plugin.Save();
            }
        }
        ImGui.Spacing();

        var noDyn = cfg.DisableDynamicResolution;
        if (ImGui.Checkbox("关闭动态分辨率（固定比例，不随转视角变化）", ref noDyn))
        { cfg.DisableDynamicResolution = noDyn; plugin.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("写入 DynamicRezoType=0。这正是渲染比例一会高一会低的根源。");

        var alwaysOn = cfg.ForceAlwaysOn;
        if (ImGui.Checkbox("DLSS 始终启用（启用条件=一直启用）", ref alwaysOn))
        { cfg.ForceAlwaysOn = alwaysOn; plugin.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("写入 DynamicRezoThreshold=0，让 DLSS 常驻，不依赖帧率触发。");

        ImGui.Separator();
        ImGui.TextColored(new System.Numerics.Vector4(1f, 0.85f, 0.4f, 1f), "提示：");
        ImGui.BulletText("切换档位立即生效，无需重启游戏。");
        ImGui.BulletText("通过游戏原生 GraphicsRezoScale 锁定渲染比例，DLSS 自动放大，不会闪烁或错位。");
        ImGui.BulletText("不依赖 DLSSTweaksConfig / dlsstweaks.ini / winmm.dll；换任何版本 nvngx_dlss.dll 均可。");
        ImGui.BulletText("需要游戏内 DLSS（画质提升形式=NVIDIA DLSS）已开启。");
    }
}
