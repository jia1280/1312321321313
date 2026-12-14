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
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;

    private const string CommandName = "/dlss";

    public Configuration Configuration { get; }
    public DlssTweaksManager Tweaks { get; }
    public RealtimeResolutionLocker ResolutionLocker { get; }
    public readonly WindowSystem WindowSystem = new("FF14Dlss");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        MigrateConfig(Configuration);

        // 游戏目录 = ffxiv_dx11.exe 所在目录
        var exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName) ?? "";
        Tweaks = new DlssTweaksManager(Log, Configuration, GameConfig, exeDir);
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

        Log.Information($"[FF14Dlss {DlssTweaksManager.Build}] 已加载，INI={Tweaks.Status}");
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("on", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = true; Save(); }
        else if (a.Equals("off", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = false; Save(); }
        else mainWindow.Toggle();
    }

    private void MigrateConfig(Configuration c)
    {
        if (c.Version >= 3) return;
        // v2 -> v3：新枚举里 Custom=5 一致；迁移日志开关、修正比例
        if (c.Preset > DlssPreset.Custom) c.Preset = DlssPreset.Balanced;
        if (c.CustomScalePercent < 50 || c.CustomScalePercent > 100) c.CustomScalePercent = 58;
        c.Version = 3;
        Save();
        Log.Information("[FF14Dlss] 配置已迁移到 v3");
    }

    public void Save() => PluginInterface.SavePluginConfig(Configuration);

    /// <summary>任何设置变更后调用：保存插件配置 + 全量同步到 dlsstweaks.ini + 热重载生效。</summary>
    public void ApplySettings()
    {
        Save();
        Tweaks.ApplyAll();
        // 实时锁定器会在下一帧自动应用新比例（每帧读 Configuration）
    }

    public void ApplyPreset(DlssPreset preset)
    {
        Configuration.Preset = preset;
        ApplySettings();
        Log.Information($"[FF14Dlss] 切换到 {preset.DisplayName()}（{preset.ScalePercent(Configuration.CustomScalePercent)}%）");
    }

    public void ApplyCustom(int percent)
    {
        Configuration.CustomScalePercent = percent;
        Configuration.Preset = DlssPreset.Custom;
        ApplySettings();
    }

    private void ToggleMainUi()
    {
        Tweaks.Refresh();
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
