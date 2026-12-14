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

    public MainWindow(Plugin plugin) : base("FF14 DLSS 档位控制器", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new System.Numerics.Vector2(460, 280),
            MaximumSize = new System.Numerics.Vector2(680, 620),
        };
    }

    public override void Draw()
    {
        var c = plugin.Configuration;
        var rl = plugin.ResolutionLocker;

        ImGui.TextColored(new System.Numerics.Vector4(0.4f, 0.8f, 1f, 1f), $"FF14 DLSS 档位控制器  [{RealtimeResolutionLocker.Build}]");
        ImGui.Separator();

        ImGui.TextColored(rl.IsReady
                ? new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f)
                : new System.Numerics.Vector4(1f, 0.85f, 0.3f, 1f),
            rl.IsReady ? $"● 实时锁定已生效（目标高 {rl.LastTargetHeight}）" : "● 实时锁定：未就绪");
        ImGui.TextWrapped($"状态: {rl.Status}");
        ImGui.Spacing();

        // ===== 档位主控制 =====
        ImGui.TextColored(new System.Numerics.Vector4(1f, 0.85f, 0.4f, 1f), "◆ DLSS 档位（切换立即生效）");
        var preset = (int)c.Preset;
        if (ImGui.Combo("档位##preset", ref preset, PresetNames, PresetNames.Length))
            plugin.ApplyPreset((DlssPreset)preset);
        int pct = c.Preset.ScalePercent(c.CustomScalePercent);
        ImGui.Text($"渲染比例: {pct}% 每轴（面积约 {pct * pct / 100f:F0}%）");
        if (c.Preset == DlssPreset.Custom)
        {
            var custom = c.CustomScalePercent;
            if (ImGui.SliderInt("自定义比例 %", ref custom, 50, 100)) plugin.ApplyCustom(custom);
        }
        ImGui.Spacing();

        // ===== 总开关 =====
        var en = c.Enabled;
        if (ImGui.Checkbox("启用实时锁定（关闭后恢复游戏原生动态分辨率）", ref en))
        {
            c.Enabled = en;
            plugin.Save();
            plugin.ResolutionLocker.Reset();
        }

        ImGui.Separator();
        ImGui.TextDisabled("命令 /dlss 打开窗口 · /dlss on|off 开关实时锁定");
    }
}
