# FF14Dlss 一键构建 + 发布打包脚本
# 1) 编译插件
# 2) 刷新本地 dev 部署目录 F:\ffxiv\FF14Dlss
# 3) 生成在线仓库用的 repo/FF14Dlss/latest.zip

$ErrorActionPreference = 'Stop'
$proj   = Join-Path $PSScriptRoot 'FF14Dlss\FF14Dlss.csproj'
$build  = Join-Path $PSScriptRoot 'FF14Dlss\bin\Release'
$deploy = 'F:\ffxiv\FF14Dlss'
$repo   = Join-Path $PSScriptRoot 'repo\FF14Dlss'

Write-Host '==> 编译 FF14Dlss...' -ForegroundColor Cyan
dotnet build $proj -c Release
if ($LASTEXITCODE -ne 0) { throw "编译失败，exit=$LASTEXITCODE" }

$json = Join-Path $PSScriptRoot 'FF14Dlss\FF14Dlss.json'
Copy-Item $json (Join-Path $build 'FF14Dlss.json') -Force

# 本地 dev 部署
New-Item -ItemType Directory -Force -Path $deploy | Out-Null
Copy-Item (Join-Path $build 'FF14Dlss.dll')       (Join-Path $deploy 'FF14Dlss.dll')       -Force
Copy-Item (Join-Path $build 'FF14Dlss.deps.json') (Join-Path $deploy 'FF14Dlss.deps.json') -Force
Copy-Item $json                                   (Join-Path $deploy 'FF14Dlss.json')       -Force

# 在线仓库打包
New-Item -ItemType Directory -Force -Path $repo | Out-Null
Copy-Item (Join-Path $build 'FF14Dlss.dll')       (Join-Path $repo 'FF14Dlss.dll')       -Force
Copy-Item (Join-Path $build 'FF14Dlss.deps.json') (Join-Path $repo 'FF14Dlss.deps.json') -Force
Copy-Item $json                                   (Join-Path $repo 'FF14Dlss.json')       -Force
Compress-Archive -Path (Join-Path $repo 'FF14Dlss.dll'), (Join-Path $repo 'FF14Dlss.json'), (Join-Path $repo 'FF14Dlss.deps.json') -DestinationPath (Join-Path $repo 'latest.zip') -Force

Write-Host "==> 本地部署: $deploy" -ForegroundColor Green
Write-Host "==> 在线包:   $repo\latest.zip" -ForegroundColor Green
Write-Host '    提交后在线安装地址: https://raw.githubusercontent.com/jia1280/FF14-DLSS-Controller/master/repo/FF14Dlss/latest.zip' -ForegroundColor Yellow
