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
        [string]$TorqueMin = '0001.800e+03',
        [int]$ResultNumber = 12712,
        [string]$Revision = '001',
        [string]$FirstField = ''
    )

    $body = $FirstField +
        (New-MtfField '30200' '02' '000' $ResultNumber.ToString('D11')) +
        (New-MtfField '30202' '02' '000' '3') +
        (New-MtfField '30203' '05' '000' '2026-07-01:00:37:42') +
        (New-MtfField '30237' '90' $TorqueUnit $Torque) +
        (New-MtfField '30241' '02' '000' '2') +
        (New-MtfField '30255' '90' $TorqueUnit $TorqueMax) +
        (New-MtfField '30256' '90' $TorqueUnit $TorqueMin)

    $count = if ($FirstField) { '008' } else { '007' }
    $header = '00001202' + $Revision + '0    00  002002' + $ResultNumber.ToString('D10') + '0000' + $count
    $frameText = $header + $body
    $frameText = [Text.Encoding]::UTF8.GetByteCount($frameText).ToString('0000') + $frameText.Substring(4)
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
if ($parsed.Torque -ne 25.67d) { throw "Unexpected torque: $($parsed.Torque)" }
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

foreach ($number in 5301, 5302, 5303, 6302, 7301, 7302, 7303, 8302, 30200, 30200123) {
    $sample = New-Mid1202Frame -ResultNumber $number
    if (-not [MesDatas.Services.TorqueControllerClient]::TryParseMid1202($sample, [ref]$parsed, [ref]$parseMessage)) {
        throw "MID1202 result $number failed: $parseMessage"
    }
    if ($parsed.ResultId -ne $number.ToString('D11') -or $parsed.TighteningStatus -or $parsed.Torque -ne 25.67d) {
        throw "Incorrect ID, NG status or torque for $number."
    }
}

# A UTF-8 field before the result ID can itself contain the digits 30200.
foreach ($revision in '001', '000', '   ') {
    $nameField = New-MtfField '30208' '07' '000' ([char]0x7ebf + '30200')
    $sample = New-Mid1202Frame -Revision $revision -FirstField $nameField
    if (-not [MesDatas.Services.TorqueControllerClient]::TryParseMid1202($sample, [ref]$parsed, [ref]$parseMessage)) {
        throw "Variable field order or revision '$revision' failed: $parseMessage"
    }
    if ($parsed.ResultId -ne '00000012712') { throw 'Incorrect ID after UTF-8 field.' }
}

# These six fields match the 180-byte log prefixes. Everything following 30205 is synthetic.
$samples = @{
    5302 = '2026-12-10:11:09:10'
    6302 = '2026-12-10:17:13:21'
    7302 = '2026-12-11:19:22:52'
}
foreach ($number in $samples.Keys) {
    $header = '222312020010    00  002002' + $number.ToString('D10') + '0000094'
    $prefix = $header +
        (New-MtfField '30200' '02' '000' $number.ToString('D11')) +
        (New-MtfField '30201' '02' '000' '1') +
        (New-MtfField '30202' '02' '000' '1') +
        (New-MtfField '30203' '05' '000' $samples[$number]) +
        (New-MtfField '30204' '02' '000' '0') +
        (New-MtfField '30205' '02' '000' '01')
    $tail = (New-MtfField '30206' '02' '000' '01') +
        (New-MtfField '30237' '90' '090' '0002.007e+03') +
        (New-MtfField '30241' '02' '000' '1') +
        (New-MtfField '30255' '90' '090' '0002.200e+03') +
        (New-MtfField '30256' '90' '090' '0001.800e+03')
    foreach ($pidNumber in 31000..31081) {
        $tail += New-MtfField $pidNumber '02' '000' '000000'
    }
    $tail += New-MtfField '31082' '02' '000' ('0' * (2223 - $prefix.Length - $tail.Length - 17))
    $sample = [Text.Encoding]::ASCII.GetBytes($prefix + $tail)
    if ($prefix.Length -ne 180 -or $sample.Length -ne 2223) { throw 'Invalid regression fixture.' }
    if (-not [MesDatas.Services.TorqueControllerClient]::TryParseMid1202($sample, [ref]$parsed, [ref]$parseMessage)) {
        throw "94-field frame $number failed: $parseMessage"
    }
    if ($parsed.ResultId -ne $number.ToString('D11') -or $parsed.TimeStamp -ne $samples[$number] -or
        -not $parsed.TighteningStatus -or $parsed.TorqueStatus -ne 1 -or $parsed.Torque -ne 2007 -or
        $parsed.TorqueMin -ne 1800 -or $parsed.TorqueMax -ne 2200 -or
        $parsed.ErrorStep -ne 0 -or $parsed.ErrorCode -ne 1 -or $parsed.ErrorValue -ne 1) {
        throw "Incorrect 94-field result for $number."
    }
}

function Assert-Mid1202Rejected([byte[]]$Bytes, [string]$Reason) {
    $result = $null
    $message = $null
    if ([MesDatas.Services.TorqueControllerClient]::TryParseMid1202($Bytes, [ref]$result, [ref]$message) -or
        $null -ne $result -or [string]::IsNullOrEmpty($message)) {
        throw "Expected rejection with an error and no data: $Reason"
    }
}

Assert-Mid1202Rejected (New-Mid1202Frame -Revision '099') 'unsupported revision'
$validText = [Text.Encoding]::ASCII.GetString($frame)
foreach ($badText in @(
    $validText.Remove(40, 3).Insert(40, '006')
    $validText.Remove(40, 3).Insert(40, '008')
    $validText.Remove(40, 3).Insert(40, '0X7')
    $validText.Replace('30200011', '30200999')
    $validText.Replace('30200011', '30201011')
    $validText.Replace('30237', '30238')
)) {
    Assert-Mid1202Rejected ([Text.Encoding]::ASCII.GetBytes($badText)) 'invalid count, length or missing PID'
}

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
