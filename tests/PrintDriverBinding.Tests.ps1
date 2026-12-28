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

$formPath = Join-Path $RepoRoot 'MesDatas\Views\Form1.cs'
$form = [System.IO.File]::ReadAllText($formPath)

Assert-Contains $form 'ResolveWindowsPrinterPort(string configuredPrinterName)' 'Printing must resolve the Windows queue port (for example USB001).'
Assert-Contains $form 'SELECT Name, PortName FROM Win32_Printer' 'Printer port lookup must read the queue name and port together.'
Assert-Contains $form 'bool switched = doc.Printer.SwitchTo(configuredPrinterName, printerPort ?? string.Empty, false);' 'CODESOFT SwitchTo must include the resolved port and retain its result.'
Assert-Contains $form 'if (!switched)' 'A false CODESOFT SwitchTo result must be handled as a failure.'
Assert-Contains $form 'EnsureCodesoftDocumentLocked(fileName);' 'Print test must verify the configured template instead of blindly reusing a cached document.'
Assert-Contains $form 'activePrinter = SwitchCodesoftPrinterLocked(printerName, printerPort);' 'Print test must re-apply and verify the configured printer every time.'
Assert-Contains $form 'printResult = doc.PrintDocument();' 'PrintDocument return code must be retained for diagnostics.'
Assert-Contains $form 'Log4netHelper.LogLabelPrint("PRINT_TEST_SUBMITTED"' 'Successful print tests must record binding and return-code diagnostics.'
Assert-Contains $form 'Log4netHelper.LogLabelPrint("PRINT_TEST_ERROR"' 'Failed print tests must preserve the actual exception in the label print log.'
Assert-Contains $form 'ResetCodesoftPrintEngineLocked();' 'Failed or stopped print operations must invalidate stale CODESOFT objects.'
Assert-Contains $form 'lock (_printerLock)' 'Shared CODESOFT document operations must be serialized.'
Assert-NotContains $form 'MessageBox.Show("打印指令已发送！");' 'The UI must not claim physical printing succeeded solely because the COM call returned.'
$swallowedInitializationCatch = 'catch (Exception)' + [Environment]::NewLine + '                {' + [Environment]::NewLine + '                    csApp = null;'
Assert-NotContains $form $swallowedInitializationCatch 'Print-test initialization exceptions must not be swallowed.'

Write-Host 'Print driver binding regression checks passed.'
