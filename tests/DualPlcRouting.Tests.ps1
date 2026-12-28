param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

$ErrorActionPreference = 'Stop'

function Assert-Contains([string]$Content, [string]$Text, [string]$Message) {
    if (-not $Content.Contains($Text)) { throw $Message }
}

function Assert-NotContains([string]$Content, [string]$Text, [string]$Message) {
    if ($Content.Contains($Text)) { throw $Message }
}

$form = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'))
$designer = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\Views\Form1.Designer.cs'))
$address = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\DataAccess\PlcAddressInfo.cs'))
$addressServer = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\DataAccess\PlcAddressServer.cs'))
$router = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\Services\PlcIoRouter.cs'))
$manager = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\Services\PlcConnectionManager.cs'))
$upload = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\Models\UploadManagerEntity.cs'))
$errorEntity = [IO.File]::ReadAllText((Join-Path $RepoRoot 'MesDatas\Models\ErrorEntity.cs'))

foreach ($column in @('BarcodePlcCode','PassStation1PlcCode','PassStation2PlcCode','PassStation3PlcCode','PrintPlcCode','DeviceParameterPlcCode','DeviceParameter1PlcCode','DeviceParameter2PlcCode','TorqueStation1PlcCode','TorqueStation3PlcCode')) {
    Assert-Contains $address "public string $column" "Missing route field $column."
    Assert-Contains $addressServer "`"$column`"" "Missing Access migration for $column."
}

foreach ($control in @('grpPlc2Config','txtPlc2Ip','txtPlc2Port','cboPlc2Type','txtPlc2Heartbeat','chkPlc2Enabled','btnPlc2Connect','cboPlcTestTarget','cboBarcodePlc','cboPassStation1Plc','cboPassStation2Plc','cboPassStation3Plc','cboPrintPlc','cboDeviceParameter1Plc','cboDeviceParameter2Plc','cboTorqueStation1Plc','cboTorqueStation3Plc')) {
    Assert-Contains $designer "this.$control = new" "Designer creation is missing for $control."
    Assert-Contains $designer "Controls.Add(this.$control)" "Designer parent attachment is missing for $control."
    Assert-Contains $designer "private " "Designer field declarations are missing."
}
Assert-NotContains $form 'InitializeDualPlcUi' 'Dual PLC controls must not be created at runtime.'
Assert-NotContains $form 'CreatePlcComboBox' 'PLC selectors must remain editable in the WinForms designer.'
Assert-Contains $form 'DefaultPlc2HeartbeatAddress = "D7107"' 'PLC2 heartbeat must default to D7107.'
Assert-Contains $designer 'this.txtPlc2Heartbeat.Text = "D7107";' 'PLC2 heartbeat designer default must be D7107.'
Assert-Contains $form '_plcManager1' 'PLC1 manager is missing.'
Assert-Contains $form '_plcManager2' 'PLC2 manager is missing.'
Assert-Contains $form 'StartConnectionTaskAsync(_plc1Config' 'PLC1 independent connection task is missing.'
Assert-Contains $form 'StartConnectionTaskAsync(_plc2Config' 'PLC2 independent connection task is missing.'
Assert-NotContains $form '_readWriteNet' 'Legacy global PLC client must be fully removed.'
Assert-NotContains $form 'isPlcConnected' 'Legacy global PLC state must be fully removed.'
Assert-Contains $router 'TryGetClient(PlcCode code' 'Router must resolve clients by stable PLC code.'
Assert-Contains $manager 'Func<string> plcHeartbeatAddressProvider, Func<string> pcHeartbeatAddressProvider' 'Each PLC manager must have independent PLC/PC heartbeat providers.'
Assert-Contains $manager 'TryWritePcHeartbeatAsync(nextPcHeartbeatValue)' 'Each PLC context must write its own PC heartbeat.'
Assert-Contains $manager 'nextPcHeartbeatValue == 0 ? (short)1 : (short)0' 'PC heartbeat must toggle between 0 and 1.'
Assert-Contains $form 'MonitorRecoverySignal(GetPlcCode(PlcAddressGroup.DeviceParameter1)' 'PLC1 recovery monitor is missing.'
Assert-Contains $form 'MonitorRecoverySignal(GetPlcCode(PlcAddressGroup.DeviceParameter2)' 'PLC2 recovery monitor is missing.'
Assert-Contains $form '_globalRecoveryLock.WaitAsync(0)' 'Global recovery must prevent simultaneous re-entry.'
Assert-Contains $manager 'ReadWriteNet = null;' 'Closing one PLC must clear its stale client reference.'
Assert-Contains $manager 'UpdateConnectionStatus(false);' 'Closing one PLC must clear its own connection state.'
Assert-Contains $upload 'public PlcCode PlcCode' 'Pass workflow context must carry PlcCode.'
Assert-Contains $errorEntity 'public PlcCode PlcCode' 'Error context must carry PlcCode.'
Assert-Contains $form 'public PlcCode PlcCode { get; set; }' 'Torque context must carry PlcCode.'

Write-Host 'Dual PLC source routing checks passed.'
