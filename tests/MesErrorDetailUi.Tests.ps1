param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
)

$ErrorActionPreference = 'Stop'

# 开发MES.exe 编译目标为 x86，若当前在 64 位 PowerShell 中运行，自动转发到 32 位 STA PowerShell。
if ([IntPtr]::Size -eq 8) {
    $ps32 = Join-Path $env:SystemRoot 'SysWOW64\WindowsPowerShell\v1.0\powershell.exe'
    & $ps32 -STA -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -RepoRoot $RepoRoot
    exit $LASTEXITCODE
}

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )
    if (-not $Condition) {
        throw "ASSERTION FAILED: $Message"
    }
}

function Assert-Contains {
    param(
        [string]$Content,
        [string]$Text,
        [string]$Message
    )
    if (-not $Content.Contains($Text)) {
        throw "ASSERTION FAILED: $Message"
    }
}

function Assert-NotContains {
    param(
        [string]$Content,
        [string]$Text,
        [string]$Message
    )
    if ($Content.Contains($Text)) {
        throw "ASSERTION FAILED: $Message"
    }
}

# =========================================================
# 1. 静态源码检查
# =========================================================
$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'
$httpPath = Join-Path $RepoRoot 'MesDatas\Utility\HttpClientUtil.cs'
$writeLogPath = Join-Path $RepoRoot 'MesDatas\Utility\WriteLog.cs'
$errorEntityPath = Join-Path $RepoRoot 'MesDatas\Models\ErrorEntity.cs'

$form = [System.IO.File]::ReadAllText($formPath)
$http = [System.IO.File]::ReadAllText($httpPath)
$writeLog = [System.IO.File]::ReadAllText($writeLogPath)
$errorEntity = [System.IO.File]::ReadAllText($errorEntityPath)

Assert-Contains $form 'private const int ErrorUiLogMaxLines = 1000;' 'Form1 must configure rtbErrorLog max lines to 1000.'
Assert-Contains $form 'rtbErrorLog.ReadOnly = true;' 'rtbErrorLog must be read-only to prevent accidental edits.'
Assert-Contains $form 'rtbErrorLog.SetUiLogLineLimit(ErrorUiLogMaxLines, trimOldestLines: true);' 'rtbErrorLog must trim oldest lines at bottom instead of clearing all lines.'
Assert-Contains $form 'HttpClientUtil.OnMesError = HandleMesErrorForUi;' 'Form1 must register unified MES error UI callback.'
Assert-Contains $form 'private static readonly TimeSpan PeriodicMesErrorCooldown = TimeSpan.FromSeconds(60);' 'Form1 must configure periodic MES error cooldown.'
Assert-Contains $form 'if (errorData.WriteToErrorLog)' 'ShowErrorToUi must respect ErrorEntity.WriteToErrorLog to avoid duplicate MES writes.'
Assert-Contains $errorEntity 'public bool WriteToErrorLog { get; set; } = true;' 'ErrorEntity must default WriteToErrorLog to true.'
Assert-Contains $http 'public static Action<MesErrorNotification> OnMesError { get; set; }' 'HttpClientUtil must expose OnMesError callback.'
Assert-Contains $writeLog 'OnRichTextBoxHandleCreated' 'WriteLog must flush queued items once RichTextBox handle is created.'
Assert-Contains $writeLog 'TrimExcessBottomLines' 'WriteLog must support trimming excess oldest lines from bottom.'
Assert-NotContains $form 'rtbErrorLog.AppendToComponent("访问接口错误，无法进行流程检查");' 'Duplicate direct route-check null error log must be removed.'

Write-Host 'Static source checks passed.'

# =========================================================
# 2. 编译产物运行时验证（HttpClientUtil 冷却/格式化 + Mock MES 服务 + WinForms WriteLog）
# =========================================================
$exePath = Join-Path $RepoRoot 'MesDatas\bin\Debug\开发MES.exe'
Assert-True (Test-Path -LiteralPath $exePath) "Compiled assembly not found: $exePath (build Debug first)."

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$debugDir = Split-Path -Parent $exePath

# 纯 C#（兼容 C# 5）的依赖解析器与 Mock HttpListener，避免 PowerShell ScriptBlock 跨线程问题。
$helperCode = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security;
using System.Text;
using System.Threading;

public static class MesTestHelper
{
    private static string _probeDir;
    private static bool _registered;

    public static void RegisterAssemblyProbe(string dir)
    {
        _probeDir = dir;
        if (_registered) return;
        _registered = true;
        AppDomain.CurrentDomain.AssemblyResolve += OnResolve;
    }

    private static Assembly OnResolve(object sender, ResolveEventArgs args)
    {
        if (string.IsNullOrEmpty(_probeDir)) return null;
        string name = new AssemblyName(args.Name).Name;
        string candidate = Path.Combine(_probeDir, name + ".dll");
        if (File.Exists(candidate))
            return Assembly.LoadFrom(candidate);
        return null;
    }
}

public sealed class MockMesHttpServer : IDisposable
{
    private readonly HttpListener _listener = new HttpListener();
    private readonly Queue<string> _responses = new Queue<string>();
    private readonly object _lock = new object();
    private Thread _worker;

    public string Url { get; private set; }

    public MockMesHttpServer(int port)
    {
        Url = "http://127.0.0.1:" + port + "/";
        _listener.Prefixes.Add(Url);
    }

    public void EnqueueJson(string jsonPayload)
    {
        string escaped = SecurityElement.Escape(jsonPayload);
        string soap = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<soap:Envelope xmlns:soap=\"http://www.w3.org/2003/05/soap-envelope\">"
            + "<soap:Body><MesServiceJsonResponse xmlns=\"http://tempuri.org/\">"
            + "<MesServiceJsonResult>" + escaped + "</MesServiceJsonResult>"
            + "</MesServiceJsonResponse></soap:Body></soap:Envelope>";
        lock (_lock)
        {
            _responses.Enqueue(soap);
        }
    }

    public void Start()
    {
        _listener.Start();
        _worker = new Thread(ServeLoop);
        _worker.IsBackground = true;
        _worker.Start();
    }

    private void ServeLoop()
    {
        while (_listener.IsListening)
        {
            try
            {
                HttpListenerContext ctx = _listener.GetContext();
                using (StreamReader reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    reader.ReadToEnd();
                }

                string body = string.Empty;
                lock (_lock)
                {
                    if (_responses.Count > 0)
                        body = _responses.Dequeue();
                }

                byte[] bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.ContentType = "text/xml; charset=utf-8";
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }
}
'@
Add-Type -TypeDefinition $helperCode -Language CSharp

[MesTestHelper]::RegisterAssemblyProbe($debugDir)
$null = [System.Reflection.Assembly]::LoadFrom((Join-Path $debugDir 'Newtonsoft.Json.dll'))
$null = [System.Reflection.Assembly]::LoadFrom((Join-Path $debugDir 'log4net.dll'))
$asm = [System.Reflection.Assembly]::LoadFrom($exePath)

$httpType = $asm.GetType('MesDatas.Utility.HttpClientUtil', $true)
$notifType = $asm.GetType('MesDatas.Utility.HttpClientUtil+MesErrorNotification', $true)
$filterType = $asm.GetType('MesDatas.Utility.HttpClientUtil+MesErrorCooldownFilter', $true)
$writeLogType = $asm.GetType('MesDatas.Utility.WriteLog', $true)

# ---------------------------------------------------------
# 2A. 冷却策略与格式化验证
# ---------------------------------------------------------
$filter = [Activator]::CreateInstance($filterType, @([TimeSpan]::FromSeconds(60)))
$t0 = [DateTime]::SpecifyKind([DateTime]::new(2026, 12, 25, 6, 0, 0), [DateTimeKind]::Utc)

# 核心业务接口不做冷却，连续相同报错每次必记
foreach ($coreFn in @('CHECKROUTE', 'GETPRDSNGROUP', 'SAVERESULT', 'GETPRINTDATA')) {
    $n = [Activator]::CreateInstance($notifType)
    $n.Function = $coreFn
    $n.Process = 'Weight'
    $n.Barcode = 'SN-CORE-001'
    $n.ErrorMessage = '测试报错'
    $msg = $n.ToErrorDetailMessage()
    Assert-True (-not $n.IsPeriodicPollingFunction()) "$coreFn must NOT be treated as periodic polling."
    Assert-True ($filter.ShouldEmit($n, $msg, $t0)) "$coreFn 1st emit must pass."
    Assert-True ($filter.ShouldEmit($n, $msg, $t0.AddMilliseconds(10))) "$coreFn 2nd emit 10ms later must NOT be throttled."
}

# 周期轮询接口（HEARTBEAT 等）启用 60 秒短冷却
foreach ($pollFn in @('HEARTBEAT', 'REPORTMACHINESTATUS', 'REPORTMACHINEALARM', 'REPORTMACHINECONFIGPARAM', 'REPORTMACHINEREALTIMEPARAM')) {
    $n = [Activator]::CreateInstance($notifType)
    $n.Function = $pollFn
    $n.ErrorMessage = '连接超时'
    $n.IsTransportError = $true
    $n.FailStage = '响应头超时'
    $n.ErrorType = 'TIMEOUT_RESPONSE_HEADER'
    $msg = $n.ToErrorDetailMessage()
    Assert-True ($n.IsPeriodicPollingFunction()) "$pollFn must be treated as periodic polling."
    Assert-True ($filter.ShouldEmit($n, $msg, $t0)) "$pollFn 1st emit must pass."
    Assert-True (-not $filter.ShouldEmit($n, $msg, $t0.AddSeconds(30))) "$pollFn identical error within 60s must be cooled down."
    Assert-True ($filter.ShouldEmit($n, $msg + '变更', $t0.AddSeconds(31))) "$pollFn different error within 60s must pass."
    Assert-True ($filter.ShouldEmit($n, $msg, $t0.AddSeconds(61))) "$pollFn identical error after 60s must pass."
}

# 格式化检查（含条码智能补全与防重复）
$nRoute = [Activator]::CreateInstance($notifType)
$nRoute.Function = 'CHECKROUTE'
$nRoute.Barcode = '810122-001'
$nRoute.ErrorMessage = 'ErrorMsg:[810122-001]主料不够'
$fmtRoute = $nRoute.ToErrorDetailMessage()
Assert-True ($fmtRoute -eq '[MES][流程检查] ErrorMsg:[810122-001]主料不够') "Unexpected route format: $fmtRoute"

$nPrint = [Activator]::CreateInstance($notifType)
$nPrint.Function = 'GETPRINTDATA'
$nPrint.Barcode = '810122-002'
$nPrint.ErrorMessage = '模板未配置'
$fmtPrint = $nPrint.ToErrorDetailMessage()
Assert-True ($fmtPrint -eq '[MES][标签打印][SN:810122-002] 模板未配置') "Unexpected print format: $fmtPrint"

$nPass = [Activator]::CreateInstance($notifType)
$nPass.Function = 'SAVERESULT'
$nPass.Process = 'Weight'
$nPass.LogFile = 'Name'
$nPass.Barcode = '810122-003'
$nPass.ErrorMessage = '工单不一致'
$fmtPass = $nPass.ToErrorDetailMessage()
Assert-True ($fmtPass -eq '[MES][产品过站-Weight][SN:810122-003] 工单不一致') "Unexpected pass format: $fmtPass"

$nRetry = [Activator]::CreateInstance($notifType)
$nRetry.Function = 'SAVERESULT'
$nRetry.Process = 'Weight'
$nRetry.LogFile = 'MES补传'
$nRetry.Barcode = '810122-004'
$nRetry.ErrorMessage = '重复过站'
$fmtRetry = $nRetry.ToErrorDetailMessage()
Assert-True ($fmtRetry -eq '[MES][MES补传-Weight][SN:810122-004] 重复过站') "Unexpected outbox retry format: $fmtRetry"

Write-Host 'Cooldown and formatting checks passed.'

# ---------------------------------------------------------
# 2B. HttpClientUtil.GetResponse 端到端 Mock MES 服务验证
# ---------------------------------------------------------
$tcp = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
$tcp.Start()
$port = $tcp.LocalEndpoint.Port
$tcp.Stop()

$server = New-Object MockMesHttpServer($port)
$server.Start()

$listType = [System.Collections.Generic.List``1].MakeGenericType($notifType)
$captured = [Activator]::CreateInstance($listType)
$onMesErrorProp = $httpType.GetProperty('OnMesError')
$actionType = [System.Action``1].MakeGenericType($notifType)
$cbDelegate = [Delegate]::CreateDelegate($actionType, $captured, $listType.GetMethod('Add'))
$onMesErrorProp.SetValue($null, $cbDelegate)

try {
    $jObjectType = [Newtonsoft.Json.Linq.JObject]
    $tokenReq = $jObjectType::Parse('{"Key":"k","Security":"s"}')
    $client = [Activator]::CreateInstance($httpType, @($tokenReq, $server.Url))
    $futureExpiry = [DateTime]::Now.AddHours(1).ToString('yyyy-MM-dd HH:mm:ss.fff')

    # Case 1: Token PASS + SAVERESULT PASS => 0 notifications
    $server.EnqueueJson("{`"Result`":`"PASS`",`"Access_Token`":`"tok1`",`"Expiredtime_Token`":`"$futureExpiry`"}")
    $server.EnqueueJson('{"Result":"PASS","ErrorCode":"","ErrorMessage":""}')
    $res1 = $client.GetResponse($server.Url, 'SAVERESULT', $jObjectType::Parse('{"Process":"Weight","BoardSideSN":"SN-PASS-1"}'), 'Name', '//MesServiceJsonResult', 0)
    Assert-True ($res1 -ne $null -and $res1['Result'].ToString() -eq 'PASS') 'Case 1 must return PASS.'
    Assert-True ($captured.Count -eq 0) "Case 1 PASS must not trigger OnMesError. Actual: $($captured.Count)"

    # Case 2: SAVERESULT FAIL => 1 notification with exact ErrorMessage
    $server.EnqueueJson('{"Result":"FAIL","ErrorCode":"2001","ErrorMessage":"上道工序未完成"}')
    $res2 = $client.GetResponse($server.Url, 'SAVERESULT', $jObjectType::Parse('{"Process":"Weight","BoardSideSN":"SN-FAIL-1"}'), 'Name', '//MesServiceJsonResult', 0)
    Assert-True ($res2 -ne $null -and $res2['Result'].ToString() -eq 'FAIL') 'Case 2 must return FAIL.'
    Assert-True ($captured.Count -eq 1) "Case 2 FAIL must trigger 1 OnMesError. Actual: $($captured.Count)"
    Assert-True ($captured[0].ToErrorDetailMessage() -eq '[MES][产品过站-Weight][SN:SN-FAIL-1] 上道工序未完成') "Case 2 message mismatch: $($captured[0].ToErrorDetailMessage())"

    # Case 3: 10001 token expired -> auto refresh -> retry PASS => STILL 1 notification total (no false alarm!)
    $server.EnqueueJson('{"Result":"FAIL","ErrorCode":"10001","ErrorMessage":"Token失效"}')
    $server.EnqueueJson("{`"Result`":`"PASS`",`"Access_Token`":`"tok2`",`"Expiredtime_Token`":`"$futureExpiry`"}")
    $server.EnqueueJson('{"Result":"PASS","ErrorCode":"","ErrorMessage":""}')
    $res3 = $client.GetResponse($server.Url, 'CHECKROUTE', $jObjectType::Parse('{"BoardSideSN":"SN-TOK-OK"}'), '流程检查', '//MesServiceJsonResult', 0)
    Assert-True ($res3 -ne $null -and $res3['Result'].ToString() -eq 'PASS') 'Case 3 must succeed after token refresh.'
    Assert-True ($captured.Count -eq 1) "Case 3 transient 10001 retry success must NOT trigger OnMesError. Actual: $($captured.Count)"

    # Case 4: GETPRINTDATA FAIL => 1 new notification (total 2)
    $server.EnqueueJson('{"Result":"FAIL","ErrorCode":"3001","ErrorMessage":"未找到打印模板"}')
    $res4 = $client.GetResponse($server.Url, 'GETPRINTDATA', $jObjectType::Parse('{"PrdSN":"SN-PRINT-1"}'), '打印接口', '//MesServiceJsonResult', 0)
    Assert-True ($captured.Count -eq 2) "Case 4 print FAIL must trigger OnMesError. Actual: $($captured.Count)"
    Assert-True ($captured[1].ToErrorDetailMessage() -eq '[MES][标签打印][SN:SN-PRINT-1] 未找到打印模板') "Case 4 message mismatch: $($captured[1].ToErrorDetailMessage())"

    # Case 5: Token acquisition FAIL on fresh client => 1 TOKEN_REFRESH_FAIL notification (total 3)
    $clientFresh = [Activator]::CreateInstance($httpType, @($tokenReq, $server.Url))
    $server.EnqueueJson('{"Result":"FAIL","ErrorCode":"9001","ErrorMessage":"密钥错误"}')
    $res5 = $clientFresh.GetResponse($server.Url, 'CHECKROUTE', $jObjectType::Parse('{"BoardSideSN":"SN-TOK-FAIL"}'), '流程检查', '//MesServiceJsonResult', 0)
    Assert-True ($res5 -eq $null) 'Case 5 token failure must return null.'
    Assert-True ($captured.Count -eq 3) "Case 5 token failure must trigger OnMesError once. Actual: $($captured.Count)"
    Assert-Contains ($captured[2].ToErrorDetailMessage()) 'Token获取失败: 密钥错误' "Case 5 message mismatch: $($captured[2].ToErrorDetailMessage())"

    # Case 6: Transport error (closed port) => 1 transport notification (total 4)
    $deadTcp = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $deadTcp.Start()
    $deadPort = $deadTcp.LocalEndpoint.Port
    $deadTcp.Stop()
    $res6 = $client.GetResponse("http://127.0.0.1:$deadPort/", 'SAVERESULT', $jObjectType::Parse('{"Process":"Weight","BoardSideSN":"SN-NET-ERR"}'), 'Name', '//MesServiceJsonResult', 0)
    Assert-True ($res6 -eq $null) 'Case 6 transport failure must return null.'
    Assert-True ($captured.Count -eq 4) "Case 6 transport failure must trigger OnMesError once. Actual: $($captured.Count)"
    Assert-True ($captured[3].IsTransportError) 'Case 6 notification must mark IsTransportError=true.'
    Assert-Contains ($captured[3].ToErrorDetailMessage()) '[MES][产品过站-Weight][SN:SN-NET-ERR] 接口异常(' "Case 6 message mismatch: $($captured[3].ToErrorDetailMessage())"

    Write-Host 'HttpClientUtil end-to-end mock MES checks passed.'
}
finally {
    $onMesErrorProp.SetValue($null, $null)
    $server.Dispose()
}

# ---------------------------------------------------------
# 2C. WriteLog WinForms 运行时验证（未切页前入队补刷 + 只读写入 + 1000行裁剪底部旧行）
# ---------------------------------------------------------
$setLimitMethod = $writeLogType.GetMethod('SetUiLogLineLimit')
$appendMethod = $writeLogType.GetMethod('AppendToComponent')

$formWin = New-Object System.Windows.Forms.Form
$formWin.ShowInTaskbar = $false
$formWin.Opacity = 0
$tabCtrl = New-Object System.Windows.Forms.TabControl
$tab1 = New-Object System.Windows.Forms.TabPage('运行界面')
$tab2 = New-Object System.Windows.Forms.TabPage('异常详情')
$rtb = New-Object System.Windows.Forms.RichTextBox
$rtb.Dock = [System.Windows.Forms.DockStyle]::Fill
$rtb.ReadOnly = $true
$rtb.WordWrap = $true
$tab2.Controls.Add($rtb)
$tabCtrl.TabPages.Add($tab1)
$tabCtrl.TabPages.Add($tab2)
$formWin.Controls.Add($tabCtrl)

try {
    $formWin.Show()
    [System.Windows.Forms.Application]::DoEvents()

    # 配置 1000 行 + 裁剪底部旧行
    $null = $setLimitMethod.Invoke($null, [object[]]@($rtb.PSObject.BaseObject, [int]1000, [bool]$true))

    # 切页前句柄尚未创建
    Assert-True (-not $rtb.IsHandleCreated) 'rtb on unselected TabPage must NOT have handle created before tab switch.'

    # 切页前先写入 3 条 MES 报错
    $null = $appendMethod.Invoke($null, [object[]]@($rtb.PSObject.BaseObject, '[MES][流程检查] BEFORE-TAB-1', [int]1000))
    $null = $appendMethod.Invoke($null, [object[]]@($rtb.PSObject.BaseObject, '[MES][产品过站-Weight] BEFORE-TAB-2', [int]1000))
    $null = $appendMethod.Invoke($null, [object[]]@($rtb.PSObject.BaseObject, '[MES][标签打印] BEFORE-TAB-3', [int]1000))
    [System.Windows.Forms.Application]::DoEvents()

    # 切换到异常详情页签，触发 HandleCreated，自动补刷积压日志
    $tabCtrl.SelectedTab = $tab2
    for ($i = 0; $i -lt 10; $i++) {
        [System.Windows.Forms.Application]::DoEvents()
        [System.Threading.Thread]::Sleep(15)
    }

    Assert-True ($rtb.IsHandleCreated) 'rtb handle must be created after switching to tab2.'
    Assert-True ($rtb.ReadOnly) 'rtb.ReadOnly must remain true after flushing logs.'
    Assert-Contains $rtb.Text 'BEFORE-TAB-1' 'Queued log 1 before tab switch must appear after opening tab.'
    Assert-Contains $rtb.Text 'BEFORE-TAB-2' 'Queued log 2 before tab switch must appear after opening tab.'
    Assert-Contains $rtb.Text 'BEFORE-TAB-3' 'Queued log 3 before tab switch must appear after opening tab.'

    # 连续写入 1005 条不同消息（包含超长会折行的文本），验证只保留最新 1000 行且不整框清零
    for ($n = 1; $n -le 1005; $n++) {
        $label = ('MSG-{0:D4}' -f $n)
        $lineText = "[MES][产品过站-Weight] $label " + ('长报文折行测试' * 6)
        $null = $appendMethod.Invoke($null, [object[]]@($rtb.PSObject.BaseObject, $lineText, [int]1000))
        if (($n % 50) -eq 0) {
            for ($p = 0; $p -lt 5; $p++) {
                [System.Windows.Forms.Application]::DoEvents()
            }
        }
    }

    for ($p = 0; $p -lt 120; $p++) {
        [System.Windows.Forms.Application]::DoEvents()
        if ($rtb.Text.Contains('MSG-1005')) { break }
        [System.Threading.Thread]::Sleep(10)
    }
    [System.Windows.Forms.Application]::DoEvents()

    $nonEmptyLines = @($rtb.Text.Split("`n") | Where-Object { $_.Length -gt 0 })
    Assert-True ($nonEmptyLines.Count -eq 1000) "rtbErrorLog must retain exactly 1000 logical lines. Actual: $($nonEmptyLines.Count)"
    Assert-Contains $nonEmptyLines[0] 'MSG-1005' "Newest line must be at index 0. Actual: $($nonEmptyLines[0])"
    Assert-Contains $nonEmptyLines[999] 'MSG-0006' "Oldest retained line must be MSG-0006. Actual: $($nonEmptyLines[999])"
    Assert-NotContains $rtb.Text 'MSG-0005' 'MSG-0005 must have been trimmed from the bottom.'
    Assert-NotContains $rtb.Text 'BEFORE-TAB-1' 'Initial pre-tab logs must have been trimmed from the bottom.'
    Assert-True ($rtb.ReadOnly) 'rtb.ReadOnly must remain true after trimming.'

    Write-Host 'WriteLog WinForms handle-flush, read-only, and 1000-line bottom-trim checks passed.'
}
finally {
    $formWin.Close()
    $formWin.Dispose()
}

Write-Host 'ALL MesErrorDetailUi tests passed!'
