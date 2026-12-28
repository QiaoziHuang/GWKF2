param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

$ErrorActionPreference = 'Stop'

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Assert-FileContains {
    param(
        [string]$Path,
        [string]$Text,
        [string]$Message
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "File does not exist: $Path"
    }

    $content = [System.IO.File]::ReadAllText($Path)
    if (-not $content.Contains($Text)) {
        throw $Message
    }
}

# ==================== 1. 运行时逻辑测试（直接编译并执行 PrintBarcodeHistoryStore） ====================
$storePath = Join-Path $RepoRoot 'MesDatas\Services\PrintBarcodeHistoryStore.cs'
$newtonsoftPath = Join-Path $RepoRoot 'packages\Newtonsoft.Json.13.0.4\lib\net45\Newtonsoft.Json.dll'

Assert-True (Test-Path -LiteralPath $storePath) "Missing $storePath"
Assert-True (Test-Path -LiteralPath $newtonsoftPath) "Missing $newtonsoftPath"

[System.Reflection.Assembly]::LoadFrom($newtonsoftPath) | Out-Null
$storeSource = [System.IO.File]::ReadAllText($storePath)
Add-Type -TypeDefinition $storeSource -ReferencedAssemblies @($newtonsoftPath, 'System.Core') -Language CSharp

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("preprint-check-test-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null

try {
    # 场景1：还原现场 00109 -> 09590 -> 00109（同时命中近1小时与最近20个）
    $file1 = Join-Path $tempDir 'scene1.json'
    $store1 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file1)
    $t0 = [DateTime]::new(2026, 12, 19, 16, 45, 26)
    $store1.RecordPrinted('810222-01108V1.4626512900109', $t0, '13063802-80-01', $false, $null)
    $store1.RecordPrinted('810222-01108V1.4626504909590', $t0.AddSeconds(39), '13063802-80-01', $false, $null)

    $res1 = $store1.Check('810222-01108V1.4626512900109', $t0.AddSeconds(70))
    Assert-True $res1.IsDuplicate 'Scene1: 00109 must be flagged as duplicate.'
    Assert-True $res1.HitWithinTimeWindow 'Scene1: 00109 must hit 1-hour window.'
    Assert-True $res1.HitWithinRecentCount 'Scene1: 00109 must hit recent-20 window.'
    Assert-True ($res1.RecentPositionFromLatest -eq 2) "Scene1: expected position 2, got $($res1.RecentPositionFromLatest)."
    $prompt1 = $res1.BuildPromptMessage()
    Assert-True ($prompt1.Contains('前一小时') -and $prompt1.Contains('最近 20 个')) 'Scene1: prompt must mention both 1-hour and recent-20 hits.'

    # 场景2：仅命中近1小时（已超出最近20个，例如高速产线 30 分钟前打了 25 片）
    $file2 = Join-Path $tempDir 'scene2.json'
    $store2 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file2)
    $store2.RecordPrinted('SN-IN-1H-ONLY', $t0, 'PLAN-A', $false, $null)
    for ($i = 1; $i -le 25; $i++) {
        $store2.RecordPrinted("SN-OTHER-$i", $t0.AddMinutes($i), 'PLAN-A', $false, $null)
    }

    $res2 = $store2.Check('SN-IN-1H-ONLY', $t0.AddMinutes(30))
    Assert-True $res2.IsDuplicate 'Scene2: barcode within 1 hour but outside recent-20 must still be flagged.'
    Assert-True $res2.HitWithinTimeWindow 'Scene2: must hit 1-hour window.'
    Assert-True (-not $res2.HitWithinRecentCount) 'Scene2: must not hit recent-20 window.'
    Assert-True ($res2.BuildPromptMessage().Contains('前一小时')) 'Scene2: prompt must mention 1-hour rule.'

    # 场景3：仅命中最近20个（停机超2小时，已超出近1小时窗口）
    $file3 = Join-Path $tempDir 'scene3.json'
    $store3 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file3)
    $store3.RecordPrinted('SN-BEFORE-BREAK', $t0, 'PLAN-A', $false, $null)
    for ($i = 1; $i -le 5; $i++) {
        $store3.RecordPrinted("SN-BREAK-$i", $t0.AddMinutes($i), 'PLAN-A', $false, $null)
    }

    $res3 = $store3.Check('SN-BEFORE-BREAK', $t0.AddHours(2).AddMinutes(5))
    Assert-True $res3.IsDuplicate 'Scene3: barcode in recent-20 after 2-hour break must still be flagged.'
    Assert-True (-not $res3.HitWithinTimeWindow) 'Scene3: must not hit 1-hour window after 2 hours.'
    Assert-True $res3.HitWithinRecentCount 'Scene3: must hit recent-20 window.'
    Assert-True ($res3.RecentPositionFromLatest -eq 6) "Scene3: expected position 6, got $($res3.RecentPositionFromLatest)."
    Assert-True ($res3.BuildPromptMessage().Contains('最近 20 个')) 'Scene3: prompt must mention recent-20 rule.'

    # 场景4：同时超出近1小时和最近20个（应放行且自动裁剪旧记录）
    $file4 = Join-Path $tempDir 'scene4.json'
    $store4 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file4)
    $store4.RecordPrinted('SN-EXPIRED', $t0, 'PLAN-A', $false, $null)
    for ($i = 1; $i -le 20; $i++) {
        $store4.RecordPrinted("SN-NEW-$i", $t0.AddHours(2).AddSeconds($i), 'PLAN-A', $false, $null)
    }

    $res4 = $store4.Check('SN-EXPIRED', $t0.AddHours(2).AddMinutes(1))
    Assert-True (-not $res4.IsDuplicate) 'Scene4: barcode outside both 1-hour and recent-20 must pass.'
    Assert-True ($store4.Count -eq 20) "Scene4: expired entry must be pruned to 20, got $($store4.Count)."

    # 场景5：忽略大小写和前后空格 + 人工放行重打去重占位
    $file5 = Join-Path $tempDir 'scene5.json'
    $store5 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file5)
    $store5.RecordPrinted('  abc-001  ', $t0, 'PLAN-A', $false, $null)
    $store5.RecordPrinted('abc-002', $t0.AddMinutes(1), 'PLAN-A', $false, $null)
    $res5a = $store5.Check('ABC-001', $t0.AddMinutes(2))
    Assert-True $res5a.IsDuplicate 'Scene5: barcode matching must ignore case and whitespace.'
    $store5.RecordPrinted('ABC-001', $t0.AddMinutes(3), 'PLAN-A', $true, $null)
    Assert-True ($store5.Count -eq 2) "Scene5: reprinting same barcode must deduplicate slot, count=$($store5.Count)."
    $res5b = $store5.Check('abc-001', $t0.AddMinutes(4))
    Assert-True ($res5b.RecentPositionFromLatest -eq 1) 'Scene5: reprinted barcode must move to latest position 1.'

    # 场景6：软件重启后从磁盘文件恢复历史
    $store1Reloaded = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file1)
    $store1Reloaded.Load()
    $res6 = $store1Reloaded.Check('810222-01108V1.4626512900109', $t0.AddMinutes(10))
    Assert-True ($res6.IsDuplicate -and $res6.HitWithinTimeWindow -and $res6.HitWithinRecentCount) 'Scene6: reloaded store must preserve persisted history.'

    # 场景7：本地缓存文件损坏时不崩溃
    $corruptFile = Join-Path $tempDir 'corrupt.json'
    [System.IO.File]::WriteAllText($corruptFile, '{bad-json')
    $storeCorrupt = New-Object MesDatas.Services.PrintBarcodeHistoryStore($corruptFile)
    $storeCorrupt.Load()
    Assert-True ($storeCorrupt.Count -eq 0) 'Scene7: corrupt file must fallback cleanly to empty store.'
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ==================== 2. 源码与界面/配置/流程接线检查 ====================
$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'
$designerPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.Designer.cs'
$systemInfoPath = Join-Path $RepoRoot 'MesDatas\DataAccess\SystemInfo.cs'
$systemInfoServerPath = Join-Path $RepoRoot 'MesDatas\DataAccess\SystemInfoServer.cs'
$projectPath = Join-Path $RepoRoot 'MesDatas\MesDatas.csproj'

Assert-FileContains $projectPath 'Services\PrintBarcodeHistoryStore.cs' 'Project must compile PrintBarcodeHistoryStore.cs.'
Assert-FileContains $designerPath 'private CheckBox chkEnablePrePrintCheck;' 'Form1.Designer.cs must declare chkEnablePrePrintCheck.'
Assert-FileContains $designerPath 'this.chkEnablePrePrintCheck.Text = "勾选启用打印前防重检查";' 'Checkbox text must be set.'
Assert-FileContains $designerPath 'this.groupBox12.Controls.Add(this.chkEnablePrePrintCheck);' 'Checkbox must be placed in groupBox12.'
Assert-FileContains $systemInfoPath 'public bool EnablePrePrintCheck { get; set; } = false;' 'SystemInfo must persist EnablePrePrintCheck.'
Assert-FileContains $systemInfoServerPath 'EnsureEnablePrePrintCheckColumn(db);' 'SystemInfoServer must auto-migrate old Access DBs.'
Assert-FileContains $formPath 'chkEnablePrePrintCheck.Checked = systemInfo.EnablePrePrintCheck;' 'Load_ProductConfig must restore chkEnablePrePrintCheck.'
Assert-FileContains $formPath 'systemInfo.EnablePrePrintCheck = chkEnablePrePrintCheck.Checked;' 'SaveAtProductConfig_Click must save chkEnablePrePrintCheck.'
Assert-FileContains $formPath 'MessageBoxDefaultButton.Button2' 'Pre-print duplicate prompt must default to No.'
Assert-FileContains $formPath 'PRINT_PRECHECK_HIT' 'Pre-print hit must be logged.'
Assert-FileContains $formPath 'PRINT_PRECHECK_CONTINUE' 'Operator Yes override must be logged.'
Assert-FileContains $formPath 'PRINT_PRECHECK_EXCLUDE' 'Operator No exclude must be logged.'
Assert-FileContains $formPath 'RecordPrintedBarcodeHistory(sn2UploadMes4Print, planNoForPrint, manualOverride);' 'Successful prints must record history.'

$formContent = [System.IO.File]::ReadAllText($formPath)
$preCheckIdx = $formContent.IndexOf('GetPrintBarcodeHistoryStore().Check(sn2UploadMes4Print)', [StringComparison]::Ordinal)
$mesPrintIdx = $formContent.IndexOf('PrintBarCodeInterface(json, "打印接口", "访问打印接口失败")', [StringComparison]::Ordinal)
Assert-True ($preCheckIdx -gt 0 -and $mesPrintIdx -gt $preCheckIdx) 'Pre-print duplicate check must run BEFORE PrintBarCodeInterface (GETPRINTDATA).'

Write-Host 'Pre-print duplicate check runtime & integration checks passed.'
