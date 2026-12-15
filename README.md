# FF14 DLSS Controller（卫月插件）

给 FF14 的 DLSS 补上游戏里缺失的 **性能 / 平衡 / 质量 / 超级性能** 档位选择，强制 DLSS 常驻，解除动态分辨率锁定。

**完全独立实现**——不依赖 `DLSSTweaksConfig`、`dlsstweaks.ini`、`winmm.dll` 或任何第三方文件。你换成 3.5.10 默认 DLL 或任何新版本 / 新模型 `nvngx_dlss.dll` 都能用。

在线订阅地址 https://github.com/jia1280/FF14-DLSS-Controller/blob/master/repo/dalamudrepo.json

## 原理

hook NVIDIA NGX 的标准 ABI（稳定接口，跨 DLSS 版本不变）：

1. `GetProcAddress("NVSDK_NGX_D3D11_EvaluateFeature")` 挂钩 DLSS 计算入口，从中拿到 NGX 参数对象。
2. 参数对象首指针是虚表，挂钩其中：
   - `SetI(idx=3)`：拦截 `PerfQualityValue`，强制改成所选档位；
   - `GetUI(idx=12)`：拦截 `OutWidth` / `OutHeight` / 动态分辨率 min-max，按所选比例重算渲染分辨率。
3. 这几步和 DLSSTweaks 做的事情一样，但代码是自己写的、只存在于本插件 DLL 里，运行时不读任何 ini、不加载任何 wrapper。

档位 → 每轴渲染比例：超级性能 33% / 性能 50% / 平衡 58% / 质量 67% / 超高画质 77% / DLAA 100% / 自定义。

## 环境

- 本机：Win11 + .NET SDK 10.0.402，Dalamud API 15（D17 / 国服 XIVLauncherCN，路径 `F:\ffxiv\XIVLauncherCN`）。
- 换机器时改 `FF14Dlss.csproj` 里的 `DalamudHookPath`，指向该机 `addon\Hooks\<版本>` 目录（里面有 `Dalamud.dll` 等）。

## 构建

```powershell
.\build-and-deploy.ps1
```

或直接：

```powershell
dotnet build FF14Dlss/FF14Dlss.csproj -c Release
Copy-Item FF14Dlss\FF14Dlss.json FF14Dlss\bin\Release\FF14Dlss.json -Force
```

输出：`FF14Dlss\bin\Release\FF14Dlss.dll` + `FF14Dlss.json` + `FF14Dlss.deps.json`。0 错误 0 警告。

## 加载（橙月：手动添加本地 DLL 路径）

编译产物已固定部署到纯英文路径（避免中文路径问题）：

```
F:\ffxiv\FF14Dlss\FF14Dlss.dll
```

`build-and-deploy.ps1` 每次会把最新 DLL 刷新到这个目录，路径永远不变，所以橙月里的设置只需填一次：

- 在橙月的 Dalamud 设置 → 开发插件/本地插件 → 添加本地 DLL 路径，填上面那个路径。
- 启动游戏（卫月注入）后，`/xlplugins` → Dev Plugins 里勾选 **FF14 DLSS Controller**。
- 建议勾选该 dev 插件的 **Start on Boot**（开机自动加载）和 **Automatic Reloading**（文件变化自动重载）——这样你重新编译后不用手动重载。
- 也可用 `/xldev` 打开开发者菜单管理。

## 使用

- `/dlss` 打开设置窗口；`/dlss on`、`/dlss off` 快速开关接管。
- 在窗口里选档位，立即生效，无需重启游戏。
- 状态显示：
  - `等待 nvngx_dlss.dll 加载`：还没进游戏触发 DLSS 初始化，进登录界面/进游戏后会自动 hook。
  - `运行中：档位与动态范围已接管`：hook 生效。
- 排错：勾选"详细日志"，用 `/xllog` 看每次参数改写。

## Git 更新流程

```powershell
# 首次：已在 FF14DLSSPlugin 目录 git init 并提交 v1.0
git pull                       # 拉取新版本源码
.\build-and-deploy.ps1         # 重新编译并把 DLL 刷新到 F:\ffxiv\FF14Dlss\
# 橙月本地 DLL 路径不变，游戏内重载 dev 插件或重启即可
```

推送到自己的远端：

```powershell
git remote add origin <你的仓库URL>
git push -u origin master
```

## 目录结构

```
FF14DLSSPlugin/
├── FF14Dlss/
│   ├── FF14Dlss.csproj       # 项目，离线引用本机 Dalamud DLL
│   ├── FF14Dlss.json         # manifest
│   ├── Plugin.cs             # 入口：命令、窗口、Framework.Update
│   ├── Configuration.cs      # 配置 + 档位映射
│   ├── NgxHook.cs            # 核心：NGX hook
│   └── Windows/MainWindow.cs # 游戏内 UI
├── build-and-deploy.ps1      # 一键构建
├── tools/parse_exports.py    # 辅助：解析 nvngx_dlss.dll 导出表
└── README.md
```
