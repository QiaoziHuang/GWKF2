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

$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'
$designerPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.Designer.cs'
$systemInfoPath = Join-Path $RepoRoot 'MesDatas\DataAccess\SystemInfo.cs'
$systemInfoServerPath = Join-Path $RepoRoot 'MesDatas\DataAccess\SystemInfoServer.cs'

foreach ($path in @($formPath, $designerPath, $systemInfoPath, $systemInfoServerPath)) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Required source file does not exist: $path"
    }
}

$form = [System.IO.File]::ReadAllText($formPath)
$designer = [System.IO.File]::ReadAllText($designerPath)
$systemInfo = [System.IO.File]::ReadAllText($systemInfoPath)
$systemInfoServer = [System.IO.File]::ReadAllText($systemInfoServerPath)

Assert-Contains $designer 'private CheckBox chkBanTorque;' 'Production config UI must declare chkBanTorque.'
Assert-Contains $designer 'this.chkBanTorque.Name = "chkBanTorque";' 'Production config UI must use the requested checkbox name.'
Assert-Contains $designer 'this.chkBanTorque.Text = "启用屏蔽1#扭力采集和转发";' 'Production config UI must identify the first controller.'
Assert-Contains $designer 'this.groupBox12.Controls.Add(this.chkBanTorque);' 'chkBanTorque must be placed in the immediate-state group.'

Assert-Contains $systemInfo 'public bool BanTorque { get; set; } = false;' 'Torque ban setting must persist and default to the existing enabled behavior.'
Assert-Contains $systemInfoServer 'EnsureBanTorqueColumn(db);' 'Old Access databases must be upgraded with the torque ban column.'
Assert-Contains $systemInfoServer 'BanTorqueColumnName = "BanTorque"' 'The torque ban database column name must remain explicit.'

Assert-Contains $form 'chkBanTorque.Checked = systemInfo.BanTorque;' 'Loading production config must populate chkBanTorque.'
Assert-Contains $form 'settings.BanTorque = chkBanTorque.Checked;' 'Saving production config must persist the first controller checkbox.'
Assert-Contains $designer 'this.chkBanTorque2.Text = "启用屏蔽2#扭力采集和转发";' 'The second controller needs a dedicated ban checkbox.'
Assert-Contains $systemInfo 'public bool BanTorque2 { get; set; } = true;' 'The second controller ban setting must be persisted and default to disabled.'
Assert-Contains $systemInfoServer 'EnsureBanTorque2Column(db);' 'Old Access databases must be upgraded with the second controller ban setting.'
Assert-Contains $form 'chkBanTorque2.Checked = systemInfo.BanTorque2;' 'Loading production config must populate the second controller checkbox.'
Assert-Contains $form 'settings.BanTorque2 = chkBanTorque2.Checked;' 'Saving production config must persist the second controller checkbox.'
Assert-Contains $form 'SetTorqueStationAsync(_firstTorqueStation, !systemInfo.BanTorque, token, restart: true)' 'The first controller startup must use its own saved ban.'
Assert-Contains $form 'SetTorqueStationAsync(_secondTorqueStation, !systemInfo.BanTorque2, token, restart: true)' 'The second controller startup must use its own saved ban.'
Assert-Contains $form 'firstChanged ? SetTorqueStationAsync(_firstTorqueStation, !settings.BanTorque, token)' 'Saving a changed first switch must only update that station.'
Assert-Contains $form 'secondChanged ? SetTorqueStationAsync(_secondTorqueStation, !settings.BanTorque2, token)' 'Saving a changed second switch must only update that station.'
Assert-Contains $form 'previous.StopIntake.Cancel();' 'A manual ban must stop receiving new results before finishing the current handshake.'
if ($form.Contains('_allDynamicTaskList.Add(Task.Run(() => InitSerialTorqueSystem()));')) {
    throw 'TCP torque controller startup must not start a serial torque meter task.'
}
Assert-Contains $form 'InitTorqueSystem(token)' 'Torque stations must be linked to dynamic-task cancellation.'

Write-Host 'Torque ban switch source checks passed.'
