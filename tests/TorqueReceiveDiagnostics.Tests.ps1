param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

$ErrorActionPreference = 'Stop'

function Assert-Contains {
    param(
        [string]$Content,
        [string]$Text,
        [string]$Message
    )

    if (-not $Content.Contains($Text)) {
        throw $Message
    }
}

function Assert-NotContains {
    param(
        [string]$Content,
        [string]$Text,
        [string]$Message
    )

    if ($Content.Contains($Text)) {
        throw $Message
    }
}

function Assert-RegexMatch {
    param(
        [string]$Content,
        [string]$Pattern,
        [string]$Message
    )

    if (-not [regex]::IsMatch($Content, $Pattern)) {
        throw $Message
    }
}

function New-Text {
    param([int[]]$Codes)
    return [string]::Concat(($Codes | ForEach-Object { [char]$_ }))
}

function Assert-TextAppearsBefore {
    param(
        [string]$Content,
        [string]$AnchorText,
        [string]$FirstText,
        [string]$SecondText,
        [string]$Message
    )

    $anchorIndex = $Content.IndexOf($AnchorText)
    $firstIndex = if ($anchorIndex -ge 0) { $Content.IndexOf($FirstText, $anchorIndex) } else { -1 }
    $secondIndex = if ($anchorIndex -ge 0) { $Content.IndexOf($SecondText, $anchorIndex) } else { -1 }

    if ($anchorIndex -lt 0 -or $firstIndex -lt 0 -or $secondIndex -lt 0 -or $firstIndex -gt $secondIndex) {
        throw $Message
    }
}

$clientPath = Join-Path $RepoRoot 'MesDatas\Services\TorqueControllerClient.cs'
$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'

foreach ($path in @($clientPath, $formPath)) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Required source file does not exist: $path"
    }
}

$client = [System.IO.File]::ReadAllText($clientPath)
$form = [System.IO.File]::ReadAllText($formPath)

$parseSuccessText = 'MID1202解析成功'
$noTorqueSummaryText = '已连接但未收到 MID1202 扭力数据'
$shortPacketText = '收到短报文'
$unknownMidText = '收到未处理 MID'
$heartbeatText = '收到心跳'

Assert-NotContains $client 'TorqueNoDataSummaryIntervalSeconds' 'Torque diagnostics must not schedule idle no-data summaries.'
Assert-NotContains $client '_lastTorqueDataReceiveTime' 'Torque diagnostics must not track idle time since the last MID1202.'
Assert-NotContains $client '_lastNoTorqueDataSummaryTime' 'Torque diagnostics must not retain idle-summary throttle state.'
Assert-NotContains $client 'ReportNoTorqueDataIfNeeded' 'Connected idle time must not generate recurring torque logs.'
Assert-NotContains $client $noTorqueSummaryText 'Connected idle time must not write no-MID1202 log lines.'
Assert-Contains $client 'BuildPacketSummary' 'Torque diagnostics must retain bounded packet summaries for abnormal packets.'

Assert-Contains $client $shortPacketText 'Torque diagnostics must retain short-packet diagnostics.'
Assert-Contains $client $unknownMidText 'Torque diagnostics must retain unknown-MID diagnostics.'
Assert-Contains $client 'case "1202":' 'The client must handle MTF6000 detailed tightening result MID1202.'
Assert-Contains $client $parseSuccessText 'Parsed torque logs must identify MID1202.'
Assert-Contains $client 'TryParseMid1202' 'MID1202 parsing must be independently testable.'
Assert-Contains $client 'pendingFrame.WriteByte(current)' 'The receive loop must retain split TCP frame bytes.'
Assert-Contains $client 'if (current == 0)' 'The receive loop must split frames only on the protocol NUL terminator.'
Assert-NotContains $client 'case "0061":' 'The MTF6000 implementation must not use the legacy MID0061 result parser.'
Assert-NotContains $client 'Torque={data.Torque}' 'Normal parsed logs must not use legacy English field names.'
Assert-NotContains $client 'Time={data.TimeStamp}' 'Normal parsed logs must not include the controller timestamp.'

Assert-RegexMatch `
    $client `
    'case\s+"9999":[\s\S]*?break;' `
    'Heartbeat MID 9999 must remain handled without falling into unknown MID logging.'

Assert-NotContains $client ('OnLog?.Invoke("' + $heartbeatText) 'Heartbeat MID 9999 must not be logged for every packet.'
Assert-NotContains $client ('OnLog?.Invoke($"' + $heartbeatText) 'Heartbeat MID 9999 must not be logged for every packet.'

Assert-Contains $form '_scanAssyTorqueQueue.Enqueue(data);' 'Scan_ASSY must enqueue parsed results for ordered PLC forwarding.'
Assert-Contains $form 'ForwardTorqueToPlcAsync(ProcessName.Scan_ASSY, data, token)' 'The FIFO worker must forward queued results to process 1.'
Assert-NotContains $form '_clientScrewBa' 'The single-controller deployment must not retain a process-3 controller client.'

Assert-NotContains $form 'BuildTorqueForwardReadyMessage' 'Form1 must not emit the duplicate ready-to-forward log node.'
Assert-NotContains $form '程序已收到扭力数据，准备转发PLC' 'The normal torque flow must not contain the legacy duplicate forwarding line.'
Write-Host 'TorqueReceiveDiagnostics source checks passed.'
