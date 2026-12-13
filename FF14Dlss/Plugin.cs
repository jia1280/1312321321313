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
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;

    private const string CommandName = "/dlss";

    public Configuration Configuration { get; }
    public GraphicsConfigLock Locker { get; }
    public readonly WindowSystem WindowSystem = new("FF14Dlss");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        Locker = new GraphicsConfigLock(Configuration, GameConfig, Log);
        mainWindow = new MainWindow(this);
        WindowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 FF14 DLSS 档位控制器（性能/平衡/质量切换）"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;

        Log.Information($"[FF14Dlss {GraphicsConfigLock.Build}] 已加载（游戏原生分辨率锁定模式）");
    }

    private void OnFrameworkUpdate(IFramework framework) => Locker.OnFrameworkUpdate();

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("on", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = true; Save(); }
        else if (a.Equals("off", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = false; Save(); }
        else mainWindow.Toggle();
    }

    public void Save() => PluginInterface.SavePluginConfig(Configuration);

    public void ApplyPreset(DlssPreset preset)
    {
        Configuration.Preset = preset;
        Save();
        Log.Information($"[FF14Dlss] 切换到 {preset.DisplayName()}（渲染比例 {preset.ScalePercent(Configuration.CustomScalePercent)}%）");
    }

    private void ToggleMainUi() => mainWindow.Toggle();

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        WindowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
        Locker.Dispose();
        Save();
    }
}
