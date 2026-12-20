# package_release.ps1
# Builds TABCoopMod (Release) and packages a drag-and-drop archive into dist/
# containing ONLY runtime files + a plain-text user guide (no install scripts).

param(
    [string]$WorkspaceDir = "",
    [string]$Version = "v0.3.12"
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

if ([string]::IsNullOrWhiteSpace($WorkspaceDir)) {
    $WorkspaceDir = Split-Path -Parent $PSScriptRoot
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

Copy-Item (Join-Path $binDir "TABCoopMod.dll") (Join-Path $stageDir "TABCoopMod.dll") -Force
Copy-Item (Join-Path $binDir "TABCoopMod.pdb") (Join-Path $stageDir "TABCoopMod.pdb") -Force
Copy-Item (Join-Path $binDir "0Harmony.dll") (Join-Path $stageDir "0Harmony.dll") -Force

$workshopLevelPath = Join-Path $WorkspaceDir "assets\workshop\CustomLevel.TABLevel"
if (-not (Test-Path $workshopLevelPath)) {
    throw "Missing Workshop compatibility placeholder level: $workshopLevelPath"
}
Copy-Item $workshopLevelPath (Join-Path $stageDir "CustomLevel.TABLevel") -Force

[System.IO.File]::WriteAllText((Join-Path $stageDir "steam_appid.txt"), "644930")

$asmVersion = "0.3.12.0"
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
  TABCoopMod ($Version) — 《亿万僵尸》2~3人合作联机 Mod 使用说明
====================================================================

【适用版本】
  仅支持 Steam 正版《They Are Billions》64位版 (v1.0.14.29)，同时原生兼容
  原版客户端与 TABModLoader (v1.1.9+) 环境（两者的覆盖安装方式完全相同）。
  所有联机玩家必须安装完全相同的 Mod 版本，且全员须同为原版或同为同一版本
  TABModLoader（大厅会自动放行纯客户端辅助子模组；零 DLL 纯数据/战役包及原版
  ZXRules.dat / ZXCampaign.dat 覆写按全员一致摘要自动放行，含 C# 脚本的子模组按
  全量摘要对齐并弹窗确认风险；创意工坊自定义地图缺资源时支持大厅内一键订阅下载
  与 32 KB 分片传输）。


【一、安装方法（解压即用）】
  1. 完全关闭正在运行的《They Are Billions》游戏。
  2. 打开 Steam 客户端 -> 右键《They Are Billions》-> 管理 -> 浏览本地文件，
     打开游戏根目录（即包含 TheyAreBillions.exe 的文件夹）。
  3. 【可选备份（注意存放位置）】如需备份原有的 TheyAreBillions.exe.config，
     请将其复制到【游戏目录以外】的其他文件夹（例如桌面）；切勿在游戏根目录下
     保留 .bak / .ori 等后缀的备份文件，否则会触发游戏原版目录名校验异常！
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


【二、如何开始联机（执政官共控模式）】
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
     - 同机双开/局域网/frp 自动搜房：房主点击【创建本地测试房间】或【创建局域网房间】后，
       客机打开大厅或点击【刷新搜索】，即可在右侧【发现的房间】列表中直接点【加入】；
       frp 公网穿透地址通过【手动填写地址加入】连过一次后，后续打开/刷新会自动探测其在线状态。
  4. 房间准备与开局：
     - 客机点击【进入准备状态】后，房主即可点击【读取存档...】、【新建生存游戏...】、
       【战役...】或【自定义地图...】开启对局（战役支持大地图同步与虫群/英雄关跳过，
       自定义地图支持随机规则脚本/弹窗锁步及 50 日挑战多阵营）。
     - 房主可在房间右侧切换新局预设：【联机均衡】（2P/3P 扩图与资源/尸潮配平）
       或【原版】。
  5. 局内协同功能：
     - 2~3 名玩家共控同一基地与共享资源，但各自拥有独立视角、框选、编队与 UI。
     - 小地图实时显示队友彩色视野框（P1 蓝 / P2 绿 / P3 橙）。
     - 战术信号打点：按住 Alt + 鼠标左键 点击地面，可向队友同步发送地图信号。
     - 同步暂停：按空格或点击右上角暂停按钮可同步冻结对局（支持暂停期间微操），
       恢复时会有 3 秒顶居中倒计时提示。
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
     - 若此前在游戏目录外（或 TABCoopMod_Logs\ConfigBackup\ 下）留有原版备份，
       将其复制回游戏根目录覆盖 TheyAreBillions.exe.config 即可（注意不要在
       游戏根目录下留下 .bak 文件）；
     - 若未备份，可在 Steam 中右键游戏 -> 属性 -> 已安装文件 ->
       “验证游戏文件的完整性”自动恢复原版文件，或将 TheyAreBillions.exe.config
       内容改回以下 3 行原版内容：

<?xml version="1.0" encoding="utf-8"?>
<configuration>
<startup><supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.6"/></startup></configuration>


【四、常见问题与排查】
  1. 启动游戏后主菜单没有【多人合作模式】按钮：
     - 确认解压位置正确：必须放在与 TheyAreBillions.exe 同级的【游戏根目录】，
       切勿放进 Mods\ 子目录或多套一层压缩包文件夹。
     - 确认 TheyAreBillions.exe.config 已被覆盖替换，且与 TABCoopMod.dll、
       0Harmony.dll 处于同一目录（游戏根目录）。
     - 若使用 TABModLoader 客户端：
       * 请检查启动的 exe 文件名是否为 TheyAreBillions.exe。部分 ModLoader 更新包
         默认名称为 TheyAreBillions_ModLoaderUpdate.exe 或 TheyAreBillions_ModLoader.exe，
         必须重命名为 TheyAreBillions.exe 后再启动（或将 TheyAreBillions.exe.config
         同目录复制一份改名为 <启动文件名>.exe.config），否则 Mod 不会加载。
       * 请使用 TABModLoader v1.1.8 及以上版本（推荐 v1.1.9+）；若游戏根目录残留
         旧版 DXVision.dll，请先清理后再启动。
       * 启动游戏后查看根目录是否生成了 TABCoopMod.log；若未生成则说明 .exe.config
         未生效，若提示“多人合作模式 (环境不兼容)”则按弹窗提示更新 ModLoader。
  2. 启动无反应或闪退：
     - 本 Mod 仅适配 64 位版本 TheyAreBillions.exe（不要运行 _x86.exe）。
     - 若发生异常，请查看游戏根目录生成的 TABCoopMod.log（以及 TABCoopMod_Logs\ 下按版本归档的历史日志）定位原因。
  3. 杀毒软件误报：
     - Mod 通过 .NET AppDomainManager 在内存中加载 Harmony 补丁（不会修改
       TheyAreBillions.exe 本体），如被拦截请将游戏目录加入白名单。
"@
[System.IO.File]::WriteAllText((Join-Path $stageDir "TABCoopMod_使用说明.txt"), $guideText, [System.Text.Encoding]::UTF8)

Write-Host "[3/3] Creating zip archive at $zipPath..."
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "Release package created successfully!"
Get-ChildItem $stageDir | Select-Object Name, Length
Get-Item $zipPath | Select-Object FullName, Length
