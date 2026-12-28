param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

$ErrorActionPreference = 'Stop'

$clientPath = Join-Path $RepoRoot 'MesDatas\Services\TorqueControllerClient.cs'
if (-not (Test-Path -LiteralPath $clientPath)) {
    throw "Required source file does not exist: $clientPath"
}

$source = [System.IO.File]::ReadAllText($clientPath)
Add-Type -TypeDefinition $source -Language CSharp

function New-MtfField {
    param(
        [string]$ParameterId,
        [string]$DataType,
        [string]$Unit,
        [string]$Value
    )

    $valueLength = [Text.Encoding]::UTF8.GetByteCount($Value)
    return $ParameterId + $valueLength.ToString('000') + $DataType + $Unit + '0000' + $Value
}

function New-Mid1202Frame {
    param(
        [string]$TorqueUnit = '090',
        [string]$Torque = '0002.567e+01',
        [string]$TorqueMax = '0002.200e+03',
        [string]$TorqueMin = '0001.800e+03'
    )

    $body =
        (New-MtfField '30200' '02' '000' '00000012712') +
        (New-MtfField '30202' '02' '000' '3') +
        (New-MtfField '30203' '05' '000' '2026-07-01:00:37:42') +
        (New-MtfField '30237' '90' $TorqueUnit $Torque) +
        (New-MtfField '30241' '02' '000' '2') +
        (New-MtfField '30255' '90' $TorqueUnit $TorqueMax) +
        (New-MtfField '30256' '90' $TorqueUnit $TorqueMin)

    $header = '0000' + '1202' + '0010' + '        ' + '00200200000127120000007'
    $frameText = $header + $body
    $frameText = $frameText.Length.ToString('0000') + $frameText.Substring(4)
    return [Text.Encoding]::UTF8.GetBytes($frameText)
}

$frame = New-Mid1202Frame
$parsed = $null
$parseMessage = $null
$ok = [MesDatas.Services.TorqueControllerClient]::TryParseMid1202($frame, [ref]$parsed, [ref]$parseMessage)

if (-not $ok) { throw "MID1202 parse failed: $parseMessage" }
if ($parsed.ResultId -ne '00000012712') { throw 'Result ID 30200 was not parsed.' }
if ($parsed.TighteningResultCode -ne 3 -or $parsed.TighteningStatus) { throw 'Overall result 30202 must map code 3 to NG.' }
if ($parsed.TorqueStatus -ne 2) { throw 'Final torque status 30241 was not parsed.' }
if ($parsed.Torque -ne [decimal]25.67) { throw "Unexpected torque: $($parsed.Torque)" }
if ($parsed.TorqueMin -ne [decimal]1800) { throw "Unexpected lower limit: $($parsed.TorqueMin)" }
if ($parsed.TorqueMax -ne [decimal]2200) { throw "Unexpected upper limit: $($parsed.TorqueMax)" }
if ([MesDatas.Services.TorqueControllerClient]::ToPlcScaledValue($parsed.Torque) -ne 2567) { throw 'Torque PLC scaling must be mNm x 100.' }
if ([MesDatas.Services.TorqueControllerClient]::ToPlcScaledValue($parsed.TorqueMin) -ne 180000) { throw 'Lower-limit PLC scaling is incorrect.' }
if ([MesDatas.Services.TorqueControllerClient]::ToPlcScaledValue($parsed.TorqueMax) -ne 220000) { throw 'Upper-limit PLC scaling is incorrect.' }

$nmFrame = New-Mid1202Frame -TorqueUnit '001' -Torque '0001.500e+00' -TorqueMax '0002.000e+00' -TorqueMin '0001.000e+00'
$nmParsed = $null
$parseMessage = $null
if (-not [MesDatas.Services.TorqueControllerClient]::TryParseMid1202($nmFrame, [ref]$nmParsed, [ref]$parseMessage)) {
    throw "Nm MID1202 parse failed: $parseMessage"
}
if ($nmParsed.Torque -ne [decimal]1500) { throw 'Nm must be normalized to mNm before PLC scaling.' }

$invalidFrame = New-Mid1202Frame
$invalidFrame[0] = [byte][char]'9'
$invalidParsed = $null
$parseMessage = $null
if ([MesDatas.Services.TorqueControllerClient]::TryParseMid1202($invalidFrame, [ref]$invalidParsed, [ref]$parseMessage)) {
    throw 'A frame with an invalid declared length must be rejected.'
}

if (-not $source.Contains('CommunicationStartCommand = "00200001006         "')) { throw 'MTF6000 communication-start revision 006 is missing.' }
if (-not $source.Contains('SubscribeTighteningResultCommand')) { throw 'MID0008 tightening-result subscription is missing.' }
if (-not $source.Contains('1201001310000000000000000000000000000001')) { throw 'MID1201/MID1202 subscription payload is missing.' }

Write-Host 'MTF6000 protocol parser checks passed.'
