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

Assert-Contains $systemInfo 'public bool BanTorqueInterlock { get; set; } = false;' 'SystemInfo must persist BanTorqueInterlock and default to false (interlock enabled).'
Assert-Contains $systemInfoServer 'BanTorqueInterlockColumnName = "BanTorqueInterlock"' 'SystemInfoServer must declare the BanTorqueInterlock column name.'
Assert-Contains $systemInfoServer 'EnsureBanTorqueInterlockColumn(db);' 'SystemInfoServer must migrate old Access databases with BanTorqueInterlock.'

Assert-Contains $designer 'private CheckBox chkBanTorqueInterlock;' 'Production config UI must declare chkBanTorqueInterlock.'
Assert-Contains $designer 'this.chkBanTorqueInterlock.Name = "chkBanTorqueInterlock";' 'Production config UI must name the interlock ban checkbox.'
Assert-Contains $designer 'this.groupBox13.Controls.Add(this.chkBanTorqueInterlock);' 'chkBanTorqueInterlock must be placed in the restart-on-save group.'

Assert-Contains $form 'chkBanTorqueInterlock.Checked = systemInfo.BanTorqueInterlock;' 'Loading production config must populate chkBanTorqueInterlock.'
Assert-Contains $form 'chkBanTorqueInterlock.Visible = isAssembly;' 'chkBanTorqueInterlock must only be visible for the assembly machine.'
Assert-Contains $form 'settings.BanTorqueInterlock = chkBanTorqueInterlock.Checked;' 'Saving production config must persist chkBanTorqueInterlock.'
Assert-Contains $form 'public bool BanInterlock { get; set; }' 'Each torque station must carry its BanInterlock setting.'
Assert-Contains $form 'BanInterlock = systemInfo.BanTorqueInterlock,' 'Starting a torque station must capture the configured BanTorqueInterlock value.'
Assert-Contains $form 'await MonitorTorqueInterlockAsync(() => false, context, intakeToken, station.BanInterlock);' 'Invalid-port interlock loop must honor station.BanInterlock.'
Assert-Contains $form 'context, stationToken, station.BanInterlock);' 'Active torque station interlock loop must honor station.BanInterlock.'
Assert-Contains $form 'if (!station.BanInterlock)' 'Stopping a torque station must skip DenyTorqueInterlockOnStop when interlock is banned.'
Assert-Contains $form 'if (banInterlock)' 'MonitorTorqueInterlockAsync must check banInterlock before writing to PLC.'
Assert-Contains $form 'await Task.Delay(Timeout.Infinite, token);' 'Banned interlock loop must wait on cancellation instead of returning early into Task.WhenAny.'

Write-Host 'Torque interlock ban switch source checks passed.'
