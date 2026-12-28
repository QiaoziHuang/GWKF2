param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path,
    [string]$MSBuildPath
)

$ErrorActionPreference = 'Stop'

function Assert-Contains([string]$Content, [string]$Text, [string]$Message) {
    if (-not $Content.Contains($Text)) { throw $Message }
}

$managerPath = Join-Path $RepoRoot 'MesDatas\Services\PlcConnectionManager.cs'
$hbLogPath = Join-Path $RepoRoot 'MesDatas\Services\PlcHeartbeatWriteLog.cs'
$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'

$manager = [IO.File]::ReadAllText($managerPath)
$hbLog = [IO.File]::ReadAllText($hbLogPath)
$form = [IO.File]::ReadAllText($formPath)

# 1.1 Polling reduction checks
Assert-Contains $form 'ManualInputBarcodePollIntervalMs = 500' 'Manual input barcode tip polling must be throttled to 500ms.'
Assert-Contains $form 'DeviceMetadataReadIntervalMs = 3000' 'Low-frequency device metadata strings must be throttled to 3000ms.'
Assert-Contains $form 'PicturePollIdleIntervalMs = 2000' 'Unconfigured picture polling must idle without hitting PLC1.'
Assert-Contains $form 'GetConfiguredPictureReadAddresses()' 'MovePictureGroup must only poll configured picture addresses.'
Assert-Contains $form 'if (triggerValue == 1)' 'Barcode scan loop must check triggerValue before reading BarcodeType.'

# Verify BarcodeType read occurs after triggerValue == 1
$triggerIndex = $form.IndexOf('int triggerValue = plcClient.ReadInt16(addrInfo.HasBarcodeTag).Content;')
$ifIndex = $form.IndexOf('if (triggerValue == 1)', $triggerIndex)
$typeIndex = $form.IndexOf('plcClient.ReadInt16(addrInfo.BarcodeType)', $triggerIndex)
if ($triggerIndex -lt 0 -or $ifIndex -lt 0 -or $typeIndex -lt $ifIndex) {
    throw 'BarcodeType must only be read when triggerValue == 1.'
}

# 1.2 In-flight single-flight guard checks
Assert-Contains $manager '_inFlightPlcHeartbeatReadTask' 'PlcConnectionManager must track in-flight PLC heartbeat read task.'
Assert-Contains $manager '_inFlightPcHeartbeatWriteTask' 'PlcConnectionManager must track in-flight PC heartbeat write task.'
Assert-Contains $manager 'RecordSkippedInFlight' 'PlcConnectionManager must skip overlapping PC heartbeat writes while previous write is in flight.'
Assert-Contains $manager 'ClearInFlightHeartbeatOperations()' 'PlcConnectionManager.Close must clear in-flight heartbeat tasks.'
Assert-Contains $hbLog 'RecordSkippedInFlight' 'PlcHeartbeatWriteLog must log skipped overlapping writes.'
Assert-Contains $hbLog 'SetDispatchElapsedMs' 'PlcHeartbeatWriteLog must record synchronous dispatch blocking time.'
Assert-Contains $form 'InFlightAckReadTask' 'TorqueStation must track in-flight ACK read task.'
Assert-Contains $form 'station.InFlightAckReadTask = readTask;' 'ReadTorqueAckValueAsync must retain in-flight read task across poll ticks.'

# 1.3 Timeout tuning checks
Assert-Contains $manager 'PlcReceiveTimeoutMs = 2000' 'PlcConnectionManager must tune ReceiveTimeOut to 2000ms.'
Assert-Contains $manager 'networkDeviceBase.ReceiveTimeOut = PlcReceiveTimeoutMs;' 'TryConnectPlcAsync must apply PlcReceiveTimeoutMs.'

# 1.4 Diagnostic fields checks
Assert-Contains $form 'ReadTorqueRequestValueBeforeClear' 'ACK timeout handling must read back Req before clearing it.'
Assert-Contains $form '"writeDataMs"' 'ACK timeout structured log must include writeDataMs.'
Assert-Contains $form '"writeReqMs"' 'ACK timeout structured log must include writeReqMs.'
Assert-Contains $form '"pollCount"' 'ACK timeout structured log must include pollCount.'
Assert-Contains $form '"maxReadMs"' 'ACK timeout structured log must include maxReadMs.'
Assert-Contains $form '"reqBeforeClear"' 'ACK timeout structured log must include reqBeforeClear.'

Write-Host 'Stage 1 static source checks passed.'

# Runtime loopback check: verify in-flight single-flight guard prevents duplicate overlapping writes during a slow response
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
    throw 'Visual Studio MSBuild.exe was not found.'
}

$compiler = Join-Path (Split-Path $MSBuildPath) 'Roslyn/csc.exe'
$projectFile = Join-Path $RepoRoot 'MesDatas/MesDatas.csproj'
$testDir = Join-Path ([IO.Path]::GetTempPath()) ('GWKF-Stage1-' + [guid]::NewGuid().ToString('N'))
$bin = Join-Path $testDir 'bin'
New-Item -ItemType Directory -Path $testDir | Out-Null

try {
    & $MSBuildPath $projectFile /nologo /t:Build /v:minimal /clp:ErrorsOnly /p:Configuration=Release /p:Platform=AnyCPU /p:GenerateManifests=false "/p:IntermediateOutputPath=$testDir/obj/" "/p:OutDir=$bin/"
    if ($LASTEXITCODE -ne 0) { throw 'MesDatas Release build failed.' }

    $harnessCs = Join-Path $testDir 'Stage1RuntimeHarness.cs'
    $harnessExe = Join-Path $bin 'Stage1RuntimeHarness.exe'
    @'
using MesDatas.Services;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal static class Stage1RuntimeHarness
{
    private static int Main()
    {
        try
        {
            TestReceiveTimeoutAndInFlightGuard();
            Console.WriteLine("Stage 1 runtime loopback check passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void TestReceiveTimeoutAndInFlightGuard()
    {
        var lines = new ConcurrentQueue<string>();
        using (var plc = new SlowMcLoopback(delayWriteIndex: 2, delayMs: 2600))
        {
            Func<string> plcAddr = () => "D7107";
            Func<string> pcAddr = () => "D7108";
            var manager = (PlcConnectionManager)Activator.CreateInstance(
                typeof(PlcConnectionManager),
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new object[] { plcAddr, pcAddr, (Action<string>)lines.Enqueue },
                null);

            using (var cts = new CancellationTokenSource())
            {
                var task = manager.StartConnectionTaskAsync("127.0.0.1", plc.Port, "MC", cts.Token);
                try
                {
                    bool finished = SpinWait.SpinUntil(() => lines.Any(l => l.Contains("超时后失败") || l.Contains("超时后成功")), TimeSpan.FromSeconds(15));
                    if (!finished)
                        throw new InvalidOperationException("Expected delayed write to complete or hit 2000ms ReceiveTimeOut. Logs:\n" + string.Join("\n", lines));

                    // Verify 2000ms ReceiveTimeOut fired BEFORE the 2600ms server delay (so it returned 超时后失败 rather than hanging 3000ms)
                    var all = lines.ToArray();
                    if (!all.Any(l => l.Contains("等待超时")))
                        throw new InvalidOperationException("Missing 1000ms 等待超时 log.");
                    if (!all.Any(l => l.Contains("超时后失败")))
                        throw new InvalidOperationException("Expected 2000ms ReceiveTimeOut to cut off 2600ms stall with 超时后失败. Logs:\n" + string.Join("\n", all));
                    if (plc.MaxConcurrentWrites > 1)
                        throw new InvalidOperationException("Single-flight guard violated: concurrent writes observed = " + plc.MaxConcurrentWrites);
                }
                finally
                {
                    cts.Cancel();
                    task.Wait(TimeSpan.FromSeconds(5));
                    manager.Close();
                }
            }
        }
    }

    private sealed class SlowMcLoopback : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Task _server;
        private volatile bool _stopping;
        private int _writes;
        private int _activeWrites;
        internal int MaxConcurrentWrites;
        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        internal SlowMcLoopback(int delayWriteIndex, int delayMs)
        {
            _listener.Start();
            _server = Task.Run(() => Serve(delayWriteIndex, delayMs));
        }

        private void Serve(int delayWriteIndex, int delayMs)
        {
            while (!_stopping)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch (SocketException) when (_stopping) { return; }

                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        using (var reader = new BinaryReader(stream))
                        {
                            short hb = 0;
                            while (!_stopping)
                            {
                                byte[] header = reader.ReadBytes(9);
                                if (header.Length < 9) return;
                                byte[] req = reader.ReadBytes(BitConverter.ToUInt16(header, 7));
                                int cmd = BitConverter.ToUInt16(req, 2);
                                bool isRead = cmd == 0x0401;
                                if (!isRead)
                                {
                                    int cur = Interlocked.Increment(ref _activeWrites);
                                    if (cur > MaxConcurrentWrites) MaxConcurrentWrites = cur;
                                    int w = Interlocked.Increment(ref _writes);
                                    try
                                    {
                                        if (w == delayWriteIndex)
                                            Thread.Sleep(delayMs);
                                    }
                                    finally
                                    {
                                        Interlocked.Decrement(ref _activeWrites);
                                    }
                                }

                                var resp = new byte[isRead ? 13 : 11];
                                resp[0] = 0xD0;
                                Array.Copy(header, 2, resp, 2, 5);
                                resp[7] = (byte)(resp.Length - 9);
                                if (isRead)
                                {
                                    hb = (short)(1 - hb);
                                    Array.Copy(BitConverter.GetBytes(hb), 0, resp, 11, 2);
                                }
                                stream.Write(resp, 0, resp.Length);
                            }
                        }
                    }
                    catch (IOException) { }
                }
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _listener.Stop();
            _server.Wait(TimeSpan.FromSeconds(4));
        }
    }
}
'@ | Set-Content -LiteralPath $harnessCs -Encoding UTF8

    $mesExe = Join-Path $bin '开发MES.exe'
    & $compiler /nologo /target:exe /platform:x86 /langversion:7.3 /codepage:65001 "/out:$harnessExe" "/reference:$mesExe" $harnessCs
    if ($LASTEXITCODE -ne 0) { throw 'Stage 1 runtime harness compilation failed.' }

    & $harnessExe
    if ($LASTEXITCODE -ne 0) { throw 'Stage 1 runtime loopback check failed.' }
}
finally {
    if (Test-Path -LiteralPath $testDir) {
        Remove-Item -LiteralPath $testDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
