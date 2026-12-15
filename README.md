# FF14 DLSS Controller

FF14 卫月插件：给游戏内 DLSS 加上**性能 / 平衡 / 质量 / 超高 / 原生**档位切换，实时生效并锁定渲染分辨率（移动/转视角不再降），**不依赖任何外部 DLL、ini 或工具**。

## 功能

- 游戏内实时切换 DLSS 渲染档位，无需重启
- 锁定渲染分辨率，动态分辨率不再把画面降下去
- 自选比例：性能 50% / 平衡 58% / 质量 67% / 超高 77% / 原生 100% / 自定义 50~100%
- 纯内存写入，无 hook、无 DLL 注入，不崩游戏

在线订阅地址 https://github.com/jia1280/FF14-DLSS-Controller/blob/master/repo/dalamudrepo.json

## 原理

游戏每帧用 `ffxiv_dx11.exe` 里的一个字段（DRS 目标渲染高）来算渲染尺寸、更新纹理。插件通过 Windows API 读写游戏内存：

- 读全局指针（RVA `0x28FDF10`）拿到渲染上下文 CTX
- 把 `CTX+0x702`（目标渲染高）每帧写回 `输出高 × 比例`
- 游戏自己从这个值按宽高比算尺寸并更新纹理，所以不会错位

因为游戏每帧都会把该字段改小（动态分辨率），插件每帧写回即可锁住。

## 安装

1. 在卫月（Dalamud）插件安装器里添加本仓库：
   `https://raw.githubusercontent.com/jia1280/FF14-DLSS-Controller/master/repo/dalamudrepo.json`
2. 安装 **FF14 DLSS Controller**，重启游戏或重载插件
3. 在游戏里开启 DLSS（画质提升形式 = NVIDIA DLSS）

## 使用

- `/dlss` 打开控制窗口
- `/dlss on` / `/dlss off` 开关实时锁定
- 窗口里选档位 → 立即生效

## 注意

- 只支持当前版本的 `ffxiv_dx11.exe`。游戏大版本更新后 exe 里的固定偏移（RVA）可能变化，届时需要重新定位后更新插件。
- 需已开启 DLSS 模式。

## 构建

```powershell
dotnet build FF14Dlss/FF14Dlss.csproj -c Release
```

依赖本机 Dalamud 运行时 DLL（`FF14Dlss.csproj` 里的 `DalamudHookPath` 指向对应 Hooks 目录）。
