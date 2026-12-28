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

function Assert-FileNotContains {
    param(
        [string]$Path,
        [string]$Text,
        [string]$Message
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        throw "File does not exist: $Path"
    }

    $content = [System.IO.File]::ReadAllText($Path)
    if ($content.Contains($Text)) {
        throw $Message
    }
}

# ==================== 1. 运行时逻辑测试（编译并执行 PrintBarcodeHistoryStore） ====================
$storePath = Join-Path $RepoRoot 'MesDatas\Services\PrintBarcodeHistoryStore.cs'
$newtonsoftPath = Join-Path $RepoRoot 'packages\Newtonsoft.Json.13.0.4\lib\net45\Newtonsoft.Json.dll'

Assert-True (Test-Path -LiteralPath $storePath) "Missing $storePath"
Assert-True (Test-Path -LiteralPath $newtonsoftPath) "Missing $newtonsoftPath"

[System.Reflection.Assembly]::LoadFrom($newtonsoftPath) | Out-Null
$storeSource = [System.IO.File]::ReadAllText($storePath)
Add-Type -TypeDefinition $storeSource -ReferencedAssemblies @($newtonsoftPath, 'System.Core') -Language CSharp

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("preprint-check-v2-test-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir | Out-Null

try {
    # 场景1：还原现场 00109 -> 09590 -> 00109（同时命中近1小时与前20个）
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

    $strictPrompt1 = $res1.BuildStrictBlockPromptMessage()
    Assert-True ($strictPrompt1.Contains('一小时内') -and $strictPrompt1.Contains('前 20 个') -and $strictPrompt1.Contains('点击【确定】通知PLC')) 'Scene1: strict prompt must mention both rules and OK action.'
    $optPrompt1 = $res1.BuildOptionalConfirmPromptMessage()
    Assert-True ($optPrompt1.Contains('强制打出条码') -and $optPrompt1.Contains('通知PLC把产品排出')) 'Scene1: optional prompt must mention Yes force print and No exclude.'
    $alarmMsg1 = $res1.BuildHomeAlarmMessage()
    Assert-True ($alarmMsg1.Contains('打印防重报警') -and $alarmMsg1.Contains('报警清除')) 'Scene1: home alarm message must instruct operator to clear alarm.'

    # 场景2：仅命中近1小时（或关系，超出最近20个）
    $file2 = Join-Path $tempDir 'scene2.json'
    $store2 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file2)
    $store2.RecordPrinted('SN-IN-1H-ONLY', $t0, 'PLAN-A', $false, $null)
    for ($i = 1; $i -le 25; $i++) {
        $store2.RecordPrinted("SN-OTHER-$i", $t0.AddMinutes($i), 'PLAN-A', $false, $null)
    }

    $res2 = $store2.Check('SN-IN-1H-ONLY', $t0.AddMinutes(30))
    Assert-True $res2.IsDuplicate 'Scene2: barcode within 1 hour (OR) must be flagged.'
    Assert-True $res2.HitWithinTimeWindow 'Scene2: must hit 1-hour window.'
    Assert-True (-not $res2.HitWithinRecentCount) 'Scene2: must not hit recent-20 window.'
    Assert-True ($res2.BuildStrictBlockPromptMessage().Contains('一小时内')) 'Scene2: strict prompt must mention 1-hour hit.'

    # 场景3：仅命中最近20个（或关系，停机超过2小时）
    $file3 = Join-Path $tempDir 'scene3.json'
    $store3 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file3)
    $store3.RecordPrinted('SN-BEFORE-BREAK', $t0, 'PLAN-A', $false, $null)
    for ($i = 1; $i -le 5; $i++) {
        $store3.RecordPrinted("SN-BREAK-$i", $t0.AddMinutes($i), 'PLAN-A', $false, $null)
    }

    $res3 = $store3.Check('SN-BEFORE-BREAK', $t0.AddHours(2).AddMinutes(5))
    Assert-True $res3.IsDuplicate 'Scene3: barcode in recent-20 after 2-hour break (OR) must be flagged.'
    Assert-True (-not $res3.HitWithinTimeWindow) 'Scene3: must not hit 1-hour window after 2 hours.'
    Assert-True $res3.HitWithinRecentCount 'Scene3: must hit recent-20 window.'
    Assert-True ($res3.RecentPositionFromLatest -eq 6) "Scene3: expected position 6, got $($res3.RecentPositionFromLatest)."
    Assert-True ($res3.BuildOptionalConfirmPromptMessage().Contains('前 20 个')) 'Scene3: optional prompt must mention recent-20 hit.'

    # 场景4：同时超出近1小时和最近20个（放行并自动裁剪）
    $file4 = Join-Path $tempDir 'scene4.json'
    $store4 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file4)
    $store4.RecordPrinted('SN-EXPIRED', $t0, 'PLAN-A', $false, $null)
    for ($i = 1; $i -le 20; $i++) {
        $store4.RecordPrinted("SN-NEW-$i", $t0.AddHours(2).AddSeconds($i), 'PLAN-A', $false, $null)
    }

    $res4 = $store4.Check('SN-EXPIRED', $t0.AddHours(2).AddMinutes(1))
    Assert-True (-not $res4.IsDuplicate) 'Scene4: barcode outside both 1-hour and recent-20 must pass.'
    Assert-True ($store4.Count -eq 20) "Scene4: expired entry must be pruned to 20, got $($store4.Count)."

    # 场景5：大小写/空格归一化 + 强制重打更新到最新位次且去重占位
    $file5 = Join-Path $tempDir 'scene5.json'
    $store5 = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file5)
    $store5.RecordPrinted('  abc-001  ', $t0, 'PLAN-A', $false, $null)
    $store5.RecordPrinted('abc-002', $t0.AddMinutes(1), 'PLAN-A', $false, $null)
    Assert-True ($store5.Check('ABC-001', $t0.AddMinutes(2)).IsDuplicate) 'Scene5: case/whitespace matching failed.'
    $store5.RecordPrinted('ABC-001', $t0.AddMinutes(3), 'PLAN-A', $true, $null)
    Assert-True ($store5.Count -eq 2) 'Scene5: reprint must not consume duplicate slot.'
    Assert-True ($store5.Check('abc-001', $t0.AddMinutes(4)).RecentPositionFromLatest -eq 1) 'Scene5: reprinted barcode must move to position 1.'

    # 场景6：重启落盘恢复与损坏文件容错
    $storeReload = New-Object MesDatas.Services.PrintBarcodeHistoryStore($file1)
    $storeReload.Load()
    Assert-True ($storeReload.Check('810222-01108V1.4626512900109', $t0.AddMinutes(10)).IsDuplicate) 'Scene6: reload must preserve history.'

    $corruptFile = Join-Path $tempDir 'corrupt.json'
    [System.IO.File]::WriteAllText($corruptFile, '{bad-json')
    $storeCorrupt = New-Object MesDatas.Services.PrintBarcodeHistoryStore($corruptFile)
    $storeCorrupt.Load()
    Assert-True ($storeCorrupt.Count -eq 0) 'Scene6: corrupt file must fallback cleanly.'
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ==================== 2. 源码、默认勾选、双模式与报警清除闭环接线检查 ====================
$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'
$designerPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.Designer.cs'
$errorEntityPath = Join-Path $RepoRoot 'MesDatas\Models\ErrorEntity.cs'
$systemInfoPath = Join-Path $RepoRoot 'MesDatas\DataAccess\SystemInfo.cs'
$systemInfoServerPath = Join-Path $RepoRoot 'MesDatas\DataAccess\SystemInfoServer.cs'
$projectPath = Join-Path $RepoRoot 'MesDatas\MesDatas.csproj'

Assert-FileContains $projectPath 'Services\PrintBarcodeHistoryStore.cs' 'Project must compile PrintBarcodeHistoryStore.cs.'
Assert-FileContains $designerPath 'this.chkEnablePrePrintCheck.Checked = true;' 'Checkbox must default to checked in Designer.'
Assert-FileContains $designerPath 'this.chkEnablePrePrintCheck.Text = "打印防重严格拦截（禁强制重打）";' 'Checkbox text must clearly indicate strict mode.'
Assert-FileContains $systemInfoPath 'public bool EnablePrePrintCheck { get; set; } = true;' 'SystemInfo.EnablePrePrintCheck must default to true.'
Assert-FileContains $systemInfoServerPath 'SET {EnablePrePrintCheckColumnName} = -1' 'Old Access DB migration must initialize EnablePrePrintCheck to true (-1).'

Assert-FileContains $errorEntityPath 'public bool ForceBlocking { get; set; }' 'ErrorEntity must support ForceBlocking.'
Assert-FileContains $errorEntityPath 'public bool ShowInRunningStatus { get; set; }' 'ErrorEntity must support ShowInRunningStatus.'
Assert-FileContains $errorEntityPath 'public Action OnCleared { get; set; }' 'ErrorEntity must support OnCleared wakeup callback.'

Assert-FileContains $formPath 'ShowStrictPrePrintDuplicateOnUi(preCheck);' 'Checked mode must show OK-only popup.'
Assert-FileContains $formPath 'MessageBoxButtons.OK' 'Strict mode popup must have only an OK button.'
Assert-FileContains $formPath 'forceBlocking: true,' 'Strict mode must raise a forced-blocking alarm.'
Assert-FileContains $formPath 'showInRunningStatus: true,' 'Strict mode alarm must render in red inside home running status.'
Assert-FileContains $formPath 'feedbackAlreadyWritten = true;' 'Strict mode must not double-write D7112=2 after ManualClear_Click.'
Assert-FileContains $formPath 'ConfirmPrePrintDuplicateOnUi(preCheck);' 'Unchecked mode must show Yes/No popup.'
Assert-FileContains $formPath 'MessageBoxButtons.YesNo' 'Unchecked mode popup must provide Yes/No buttons.'
Assert-FileContains $formPath 'MessageBoxDefaultButton.Button2' 'Unchecked mode popup must default to No.'
Assert-FileContains $formPath 'PRINT_PRECHECK_STRICT_ALARM' 'Strict alarm entry must be logged.'
Assert-FileContains $formPath 'PRINT_PRECHECK_CLEAR_EXCLUDE' 'Strict alarm clear exclude must be logged.'
Assert-FileContains $formPath 'PRINT_PRECHECK_FORCE_PRINT' 'Optional mode Yes force-print must be logged.'
Assert-FileContains $formPath 'PRINT_PRECHECK_EXCLUDE' 'Optional mode No exclude must be logged.'
Assert-FileNotContains $formPath 'PRINT_DUPLICATE_SKIP' 'Legacy silent duplicate skip must be removed so both modes enforce pre-print checks.'

$formContent = [System.IO.File]::ReadAllText($formPath)
$preCheckIdx = $formContent.IndexOf('GetPrintBarcodeHistoryStore().Check(sn2UploadMes4Print)', [StringComparison]::Ordinal)
$mesPrintIdx = $formContent.IndexOf('PrintBarCodeInterface(json, "打印接口", "访问打印接口失败")', [StringComparison]::Ordinal)
Assert-True ($preCheckIdx -gt 0 -and $mesPrintIdx -gt $preCheckIdx) 'Pre-print duplicate check must run BEFORE PrintBarCodeInterface (GETPRINTDATA).'

Write-Host 'Pre-print duplicate check V2 (strict/optional + alarm clear) checks passed.'
