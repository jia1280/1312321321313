# FF14Dlss 一键构建脚本
# 用途：git pull 更新源码后，运行本脚本重新编译出最新 DLL 到 bin\Release。
# Dalamud 已把 bin\Release 注册为 dev 插件目录，游戏重启后自动加载最新 DLL。

$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'FF14Dlss\FF14Dlss.csproj'
$out  = Join-Path $PSScriptRoot 'FF14Dlss\bin\Release'

Write-Host '==> 编译 FF14Dlss...' -ForegroundColor Cyan
dotnet build $proj -c Release
if ($LASTEXITCODE -ne 0) { throw "编译失败，exit=$LASTEXITCODE" }

# 确保 manifest 与 DLL 同目录（Dalamud dev 插件需要）
$json = Join-Path $PSScriptRoot 'FF14Dlss\FF14Dlss.json'
Copy-Item $json (Join-Path $out 'FF14Dlss.json') -Force

Write-Host "==> 完成。DLL 输出目录：$out" -ForegroundColor Green
Write-Host '    游戏内执行 /xlplugins -> Dev Plugins -> 重载，或重启游戏即可加载最新版。' -ForegroundColor Yellow
Write-Host '    打开设置窗口：/dlss' -ForegroundColor Yellow
