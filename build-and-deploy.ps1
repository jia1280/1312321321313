# FF14Dlss 一键构建脚本
# 用途：git pull 更新源码后，运行本脚本重新编译出最新 DLL 到 bin\Release。
# Dalamud 已把 bin\Release 注册为 dev 插件目录，游戏重启后自动加载最新 DLL。

$ErrorActionPreference = 'Stop'
$proj   = Join-Path $PSScriptRoot 'FF14Dlss\FF14Dlss.csproj'
$build  = Join-Path $PSScriptRoot 'FF14Dlss\bin\Release'
# 橙月里手动添加的“本地 DLL 路径”固定指向这里；更新时只刷新内容，路径不变。
$deploy = 'F:\ffxiv\FF14Dlss'

Write-Host '==> 编译 FF14Dlss...' -ForegroundColor Cyan
dotnet build $proj -c Release
if ($LASTEXITCODE -ne 0) { throw "编译失败，exit=$LASTEXITCODE" }

# 确保 manifest 与 DLL 同目录（Dalamud dev 插件需要）
$json = Join-Path $PSScriptRoot 'FF14Dlss\FF14Dlss.json'
Copy-Item $json (Join-Path $build 'FF14Dlss.json') -Force

# 刷新到固定部署目录（橙月本地 DLL 路径指向此处）
New-Item -ItemType Directory -Force -Path $deploy | Out-Null
Copy-Item (Join-Path $build 'FF14Dlss.dll')       (Join-Path $deploy 'FF14Dlss.dll')       -Force
Copy-Item (Join-Path $build 'FF14Dlss.deps.json') (Join-Path $deploy 'FF14Dlss.deps.json') -Force
Copy-Item $json                                   (Join-Path $deploy 'FF14Dlss.json')       -Force

Write-Host "==> 已刷新部署目录：$deploy" -ForegroundColor Green
Write-Host '    橙月里“本地 DLL 路径”填：F:\ffxiv\FF14Dlss\FF14Dlss.dll' -ForegroundColor Yellow
Write-Host '    游戏内 /xlplugins 重载 dev 插件，或重启游戏即可加载最新版。' -ForegroundColor Yellow
Write-Host '    打开设置窗口：/dlss' -ForegroundColor Yellow
