# package_release.ps1
# Builds TABCoopMod (Release) and packages a drag-and-drop archive into dist/
# containing ONLY runtime files + a plain-text user guide (no install scripts).

param(
    [string]$WorkspaceDir = "",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

if ([string]::IsNullOrWhiteSpace($WorkspaceDir)) {
    $WorkspaceDir = Split-Path -Parent $PSScriptRoot
}

# Keep the zip name / config version in sync with ModInfo.cs unless -Version is passed explicitly.
$modInfoPath = Join-Path $WorkspaceDir "src\TABCoopMod\Core\ModInfo.cs"
$asmVersion = "0.2.14.0"
$modVersion = "0.2.14-6p"
if (Test-Path $modInfoPath) {
    $modInfoText = Get-Content $modInfoPath -Raw
    $mv = [regex]::Match($modInfoText, 'Version\s*=\s*"([^"]+)"')
    if ($mv.Success) { $modVersion = $mv.Groups[1].Value }
    $av = [regex]::Match($modInfoText, 'AssemblyVersion\s*=\s*"([^"]+)"')
    if ($av.Success) { $asmVersion = $av.Groups[1].Value }
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = "v$modVersion"
}

Write-Host "[1/3] Building TABCoopMod (Release)..."
dotnet build "$WorkspaceDir\src\TABCoopMod\TABCoopMod.csproj" -c Release
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed!"
}

$binDir = Join-Path $WorkspaceDir "src\TABCoopMod\bin\Release"
$distRoot = Join-Path $WorkspaceDir "dist"
$pkgName = "TABCoopMod-$Version"
$stageDir = Join-Path $distRoot $pkgName
$zipPath = Join-Path $distRoot "$pkgName.zip"

Write-Host "[2/3] Staging release files in $stageDir..."
if (Test-Path $stageDir) {
    Remove-Item $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

$requiredFiles = @("TABCoopMod.dll", "0Harmony.dll")
foreach ($file in $requiredFiles) {
    $src = Join-Path $binDir $file
    if (-not (Test-Path $src)) {
        throw "Required build output missing: $src"
    }
    Copy-Item $src (Join-Path $stageDir $file) -Force
}

$pdbPath = Join-Path $binDir "TABCoopMod.pdb"
if (Test-Path $pdbPath) {
    Copy-Item $pdbPath (Join-Path $stageDir "TABCoopMod.pdb") -Force
}

$workshopLevelPath = Join-Path $WorkspaceDir "assets\workshop\CustomLevel.TABLevel"
if (-not (Test-Path $workshopLevelPath)) {
    throw "Missing Workshop compatibility placeholder level: $workshopLevelPath"
}
Copy-Item $workshopLevelPath (Join-Path $stageDir "CustomLevel.TABLevel") -Force

[System.IO.File]::WriteAllText((Join-Path $stageDir "steam_appid.txt"), "644930")

$asmVersion = "0.3.0.0"
if ($Version -match '(\d+)\.(\d+)\.(\d+)') {
    $asmVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"
}

$configXml = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <startup>
    <supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.6"/>
  </startup>
  <runtime>
    <appDomainManagerAssembly value="TABCoopMod, Version=$asmVersion, Culture=neutral, PublicKeyToken=null" />
    <appDomainManagerType value="TABCoopMod.Bootstrap.ModAppDomainManager" />
  </runtime>
</configuration>
"@
[System.IO.File]::WriteAllText((Join-Path $stageDir "TheyAreBillions.exe.config"), $configXml, [System.Text.Encoding]::UTF8)

$guideText = @"
====================================================================
  TABCoopMod ($Version) — 《亿万僵尸》2~6人合作联机 Mod 使用说明
====================================================================

【适用版本】
  仅支持 Steam 正版《They Are Billions》64位版 (v1.0.14.29)，同时原生兼容
  原版客户端与 TABModLoader (v1.1.9+) 环境（两者的覆盖安装方式完全相同）。
  所有联机玩家必须安装完全相同的 Mod 版本，且全员须同为原版或同为同一版本
  TABModLoader（大厅会自动放行纯客户端辅助子模组，并拦截影响同步的子模组）。


【一、安装方法（解压即用）】
  1. 完全关闭正在运行的《They Are Billions》游戏。
  2. 打开 Steam 客户端 -> 右键《They Are Billions》-> 管理 -> 浏览本地文件，
     打开游戏根目录（即包含 TheyAreBillions.exe 的文件夹）。
  3. 【强烈建议先备份】将游戏根目录中原有的 TheyAreBillions.exe.config
     复制到游戏目录之外（例如 %USERPROFILE%\Documents\TABCoopMod_Config_Backup\
     TheyAreBillions.exe.config.original）。
     不要改名为 TheyAreBillions.exe.config.bak，也不要留在游戏根目录，
     否则可能触发游戏反盗版检查。
  4. 将本压缩包内的所有文件直接解压复制到游戏根目录，提示替换
     TheyAreBillions.exe.config 时选择“替换/覆盖”。

  解压后游戏根目录应包含以下新增/更新文件：
    - TABCoopMod.dll
    - TABCoopMod.pdb
    - 0Harmony.dll
    - CustomLevel.TABLevel       (创意工坊自定义地图列表兼容占位文件)
    - steam_appid.txt
    - TheyAreBillions.exe.config   (已替换)
    - TABCoopMod_使用说明.txt


【二、如何开始联机（执政官共控 / 独立基地合作）】
  1. 像平时一样从 Steam 启动《They Are Billions》。
  2. 在主菜单可以看到新增按钮【多人合作模式】（快捷键 K），点击进入等候大厅。
  3. Steam 好友联机：
     - 房主：点击【创建 Steam 房间】，进入等候房间后可点击邀请按钮或通过
       Steam 界面（Shift+Tab）邀请好友。
     - 客机：直接接受房主的 Steam 邀请即可自动加入（如果当前未启动游戏，
       可通过 Steam 邀请启动并自动接入）。
     - 自动直连加速：通过 Steam 大厅接头后，Mod 会自动尝试局域网/公网 IPv6/STUN UDP
       直连升级并在大厅顶部实时显示链路与 RTT；若双方网络受限无法直连，
       会自动通过隔离后的 Steam 多通道保底。
     - 同机双开本地测试：房主点击【创建本地测试房间】（127.0.0.1:27099），
       另一窗口点击【加入本地房间】即可。
     - 局域网/内网穿透：房主点击【创建局域网房间】并输入监听端口（默认 27099）；
       客机点击【加入局域网房间】，输入 房主IP:端口 或 域名:端口（如 SakuraFRP）。
  4. 房间准备与开局：
     - 客机点击【进入准备状态】后，房主即可点击【新建生存游戏...】、【从存档加载...】
       或【自定义地图...】开启对局。
     - 房主可在房间右侧切换新局模式：【执政官共控】（最多 6 人共控一城）或
       【独立基地】（最多 6 人自由选择阵营，同阵营玩家共控同一基地，没人选的阵营不生成基地，
       房主支持【随机均匀分配】）；以及新局预设：【联机均衡】/【联机均衡+】/【原版纯净】。
  5. 局内协同功能：
     - 2~6 名玩家各自拥有独立视角、框选、编队与 UI；独立基地模式下按 F7 打开奇观众筹与贸易面板。
     - 小地图实时显示队友彩色视野框（P1 蓝 / P2 绿 / P3 橙 / P4 紫 / P5 金 / P6 品红）。
     - 战术信号打点：按住 Alt + 鼠标左键 点击地面，可向队友同步发送地图信号。
     - 同步暂停：按空格或点击右上角暂停按钮可同步冻结对局（支持暂停期间微操），
       恢复时会有 3 秒顶居中倒计时提示（支持右上角按钮开关）。
     - 原生一键上塔 / 下塔：默认按 F 键一键上塔（Ctrl+F 每座空塔仅进 1 人，
       Shift+F 追加队列；多阵营优先进己方塔、无空位时借用附近队友空塔），
       按 V 键或 Alt+F 一键下塔（撤回已选塔 / 鼠标悬停塔 / 40格视野内自己的驻兵，
       可在 文档\My Games\They Are Billions\TABCoopMod_Prefs.txt 自定义键位与半径）。


【三、卸载方法】
  1. 关闭游戏。
  2. 删除游戏根目录下的以下文件：
       TABCoopMod.dll
       TABCoopMod.pdb
       0Harmony.dll
       CustomLevel.TABLevel（如存在）
       steam_appid.txt
       TABCoopMod.log（如存在）
       TABCoopMod_Logs\ 目录（如存在）
       TABCoopMod_使用说明.txt
  3. 还原 TheyAreBillions.exe.config：
     - 从游戏目录外的备份复制回游戏根目录，例如：
       %USERPROFILE%\Documents\TABCoopMod_Config_Backup\TheyAreBillions.exe.config.original
     - 不要使用游戏根目录下的 .bak 文件；如果从未备份，可在 Steam 中
       右键游戏 -> 属性 -> 已安装文件 -> “验证游戏文件的完整性”自动恢复原版，
       或将 TheyAreBillions.exe.config 内容改回以下 3 行原版内容：

<?xml version="1.0" encoding="utf-8"?>
<configuration>
<startup><supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.6"/></startup></configuration>


【四、常见问题与排查】
  1. 启动游戏后主菜单没有【多人合作模式】按钮：
     - 请确认解压目标目录正确（必须与 TheyAreBillions.exe 在同一层，
       不要多套一层子文件夹）。
     - 请确认 TheyAreBillions.exe.config 已被成功覆盖，且与 TABCoopMod.dll、
       0Harmony.dll 位于同一目录。
  2. 启动无反应或闪退：
     - 本 Mod 仅适配 64 位版本 TheyAreBillions.exe（不要运行 _x86.exe）。
     - 若发生异常，请查看游戏目录下 TABCoopMod_Logs\ 中的运行日志（含按版本归档的历史日志）定位原因。
  3. 杀毒软件误报：
     - Mod 通过 .NET AppDomainManager 在内存中加载 Harmony 补丁（不会修改
       TheyAreBillions.exe 本体），如被拦截请将游戏目录加入白名单。
"@
[System.IO.File]::WriteAllText((Join-Path $stageDir "TABCoopMod_使用说明.txt"), $guideText, [System.Text.Encoding]::UTF8)

Write-Host "[3/3] Creating zip archive at $zipPath..."
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
# Use the Encoding overload so non-ASCII filenames (e.g. the Chinese guide) are stored
# as UTF-8 entries instead of being mangled by Compress-Archive on Windows PowerShell 5.1.
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false,
    [System.Text.Encoding]::UTF8)

Write-Host "Release package created successfully!"
Write-Host "Zip contents:"
$zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $zip.Entries | Select-Object FullName, Length | Format-Table -AutoSize
}
finally {
    $zip.Dispose()
}
Get-Item $zipPath | Select-Object FullName, Length

# Keep dist/ clean: only the zip remains.
Remove-Item $stageDir -Recurse -Force
Write-Host "Staging directory cleaned: $stageDir"
