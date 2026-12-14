using System.Diagnostics;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FF14Dlss.Windows;

namespace FF14Dlss;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;

    private const string CommandName = "/dlss";

    public Configuration Configuration { get; }
    public RealtimeResolutionLocker ResolutionLocker { get; }
    public readonly WindowSystem WindowSystem = new("FF14Dlss");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        MigrateConfig(Configuration);

        ResolutionLocker = new RealtimeResolutionLocker(Log, Framework, Configuration);

        mainWindow = new MainWindow(this);
        WindowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 FF14 DLSS 档位控制器（性能/平衡/质量切换，实时生效）"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        Log.Information($"[FF14Dlss {RealtimeResolutionLocker.Build}] 已加载，实时锁定器已启动");
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("on", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = true; Save(); ResolutionLocker.Reset(); }
        else if (a.Equals("off", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = false; Save(); ResolutionLocker.Reset(); }
        else mainWindow.Toggle();
    }

    private void MigrateConfig(Configuration c)
    {
        if (c.Version >= 3) return;
        if (c.Preset > DlssPreset.Custom) c.Preset = DlssPreset.Balanced;
        if (c.CustomScalePercent < 50 || c.CustomScalePercent > 100) c.CustomScalePercent = 58;
        c.Version = 3;
        Save();
        Log.Information("[FF14Dlss] 配置已迁移到 v3");
    }

    public void Save() => PluginInterface.SavePluginConfig(Configuration);

    /// <summary>档位或设置变更：保存配置即可，实时锁定器每帧读 Configuration 自动生效。</summary>
    public void ApplySettings() => Save();

    public void ApplyPreset(DlssPreset preset)
    {
        Configuration.Preset = preset;
        Save();
        Log.Information($"[FF14Dlss] 切换到 {preset.DisplayName()}（{preset.ScalePercent(Configuration.CustomScalePercent)}%）");
    }

    public void ApplyCustom(int percent)
    {
        Configuration.CustomScalePercent = percent;
        Configuration.Preset = DlssPreset.Custom;
        Save();
    }

    private void ToggleMainUi()
    {
        mainWindow.Toggle();
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        WindowSystem.RemoveAllWindows();
        ResolutionLocker.Dispose();
        CommandManager.RemoveHandler(CommandName);
        Save();
    }
}
