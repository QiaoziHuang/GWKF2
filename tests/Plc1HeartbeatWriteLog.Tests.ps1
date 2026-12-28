param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [string]$MSBuildPath
)

$ErrorActionPreference = 'Stop'

if (-not $MSBuildPath) {
    $msBuildCommand = Get-Command MSBuild.exe -ErrorAction SilentlyContinue
    if ($msBuildCommand) {
        $MSBuildPath = $msBuildCommand.Source
    } else {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        if (Test-Path -LiteralPath $vswhere) {
            $MSBuildPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
        }
    }
}
if (-not $MSBuildPath) {
    throw 'Visual Studio MSBuild.exe was not found. Pass -MSBuildPath from a Visual Studio developer shell.'
}

$compiler = Join-Path (Split-Path $MSBuildPath) 'Roslyn/csc.exe'
$projectFile = Join-Path $RepoRoot 'MesDatas/MesDatas.csproj'
$testDirectory = Join-Path ([IO.Path]::GetTempPath()) ('GWKF-Plc1Heartbeat-' + [guid]::NewGuid().ToString('N'))
$bin = Join-Path $testDirectory 'bin'
New-Item -ItemType Directory -Path $testDirectory | Out-Null

& $MSBuildPath $projectFile /nologo /t:Build /v:minimal /clp:ErrorsOnly /p:Configuration=Debug /p:Platform=AnyCPU /p:GenerateManifests=false "/p:IntermediateOutputPath=$testDirectory/obj/" "/p:OutDir=$bin/"
if ($LASTEXITCODE -ne 0) { throw 'MesDatas Debug build failed.' }

$mesExecutable = Join-Path $bin '开发MES.exe'
$harness = Join-Path $bin 'Plc1HeartbeatWriteLogHarness.exe'
& $compiler /nologo /target:exe /platform:x86 /langversion:7.3 /codepage:65001 "/out:$harness" "/reference:$mesExecutable" "/reference:$bin/log4net.dll" (Join-Path $PSScriptRoot 'Plc1HeartbeatWriteLogHarness.cs')
if ($LASTEXITCODE -ne 0) { throw 'Heartbeat test harness compilation failed.' }

# Keep all test logging in the temporary directory.
$configFile = Join-Path $bin 'Log4net.config'
[xml]$config = [IO.File]::ReadAllText($configFile)
$appender = $config.SelectSingleNode("/log4net/appender[@name='Plc1CommunicationAppender']")
$fileNode = $appender.SelectSingleNode('file')
if ($fileNode.GetAttribute('value') -ne 'D:\KaiFaLogs\心跳交互\') {
    throw 'Unexpected production heartbeat log directory.'
}
foreach ($node in @($config.SelectNodes("/log4net/*[not(@name='Plc1CommunicationLog' or @name='Plc1CommunicationAppender')]"))) {
    [void]$node.ParentNode.RemoveChild($node)
}
$logDirectory = Join-Path $testDirectory '心跳交互'
$fileNode.SetAttribute('value', $logDirectory + [IO.Path]::DirectorySeparatorChar)
$clock = $config.CreateElement('dateTimeStrategy')
$clock.SetAttribute('type', 'HeartbeatTestClock, Plc1HeartbeatWriteLogHarness')
[void]$appender.AppendChild($clock)
$config.Save($configFile)

foreach ($round in 1..3) {
    & $harness $round.ToString() $logDirectory
    if ($LASTEXITCODE -ne 0) { throw "PLC1 heartbeat test round $round failed." }
}

Write-Host "Test TXT directory: $logDirectory"
