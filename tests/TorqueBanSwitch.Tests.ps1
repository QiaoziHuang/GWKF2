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
Assert-Contains $designer 'this.chkBanTorque.Text = "启用屏蔽扭力采集和转发";' 'Production config UI must show the requested checkbox text.'
Assert-Contains $designer 'this.groupBox12.Controls.Add(this.chkBanTorque);' 'chkBanTorque must be placed in the immediate-state group.'

Assert-Contains $systemInfo 'public bool BanTorque { get; set; } = false;' 'Torque ban setting must persist and default to the existing enabled behavior.'
Assert-Contains $systemInfoServer 'EnsureBanTorqueColumn(db);' 'Old Access databases must be upgraded with the torque ban column.'
Assert-Contains $systemInfoServer 'BanTorqueColumnName = "BanTorque"' 'The torque ban database column name must remain explicit.'

Assert-Contains $form 'chkBanTorque.Checked = systemInfo.BanTorque;' 'Loading production config must populate chkBanTorque.'
Assert-Contains $form 'systemInfo.BanTorque = chkBanTorque.Checked;' 'Saving production config must persist chkBanTorque.'
Assert-Contains $form 'if (!chkBanTorque.GetPropertySafely(c => c.Checked))' 'Dynamic task startup must skip the torque controller system while banned.'
Assert-Contains $form 'if (chkBanTorque.GetPropertySafely(c => c.Checked)) return;' 'InitTorqueSystem must retain a defensive torque ban guard.'
if ($form.Contains('_allDynamicTaskList.Add(Task.Run(() => InitSerialTorqueSystem()));')) {
    throw 'The current single-controller deployment must not start a serial torque meter task.'
}
Assert-Contains $form 'InitTorqueSystem(token)' 'The single MTF6000 task must be linked to dynamic-task cancellation.'

Write-Host 'Torque ban switch source checks passed.'
