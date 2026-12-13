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
            MinimumSize = new System.Numerics.Vector2(440, 280),
            MaximumSize = new System.Numerics.Vector2(620, 700),
        };
    }

    public override void Draw()
    {
        var cfg = plugin.Configuration;
        plugin.Tweaks.Refresh();

        ImGui.TextColored(new System.Numerics.Vector4(0.4f, 0.8f, 1f, 1f), $"FF14 DLSS 档位控制器  [{DlssTweaksManager.Build}]");
        ImGui.Separator();
        ImGui.TextWrapped("通过 DLSSTweaks 的 INI 热重载实时切换 DLSS 渲染档位。选档后立即生效，无需重启游戏。");
        ImGui.Spacing();

        var statusColor = plugin.Tweaks.IsActive
            ? new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f)
            : new System.Numerics.Vector4(1f, 0.7f, 0.3f, 1f);
        ImGui.TextColored(statusColor, $"状态: {plugin.Tweaks.Status}");
        ImGui.TextWrapped(plugin.Tweaks.Diagnostics);
        ImGui.Spacing();

        ImGui.Text("选择 DLSS 档位：");
        var preset = (int)cfg.Preset;
        if (ImGui.Combo("档位##preset", ref preset, PresetNames, PresetNames.Length))
            plugin.ApplyPreset((DlssPreset)preset);

        int pct = cfg.Preset.ScalePercent(cfg.CustomScalePercent);
        ImGui.TextColored(new System.Numerics.Vector4(0.8f, 0.8f, 0.8f, 1f),
            $"当前档位比例: {pct}% 每轴（面积约 {pct * pct / 100f:F0}%）");

        if (cfg.Preset == DlssPreset.Custom)
        {
            var custom = cfg.CustomScalePercent;
            if (ImGui.SliderInt("自定义比例 %", ref custom, 50, 100))
                plugin.ApplyCustom(custom);
        }
        ImGui.Spacing();

        ImGui.Separator();
        ImGui.TextColored(new System.Numerics.Vector4(1f, 0.85f, 0.4f, 1f), "提示：");
        ImGui.BulletText("档位写入 dlsstweaks.ini 的所有质量档，DLSSTweaks 自动热重载。");
        ImGui.BulletText("需保持 DLSSTweaks（winmm.dll）已安装且其 INI 监控开启。");
        ImGui.BulletText("命令 /dlss 打开本窗口。游戏内 DLSS 需已开启。");
    }
}
