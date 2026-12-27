# Correlate an unfiltered discovery run and the isolated runs of the same build.
# Never publish the private replay TRX. The output contains counters only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Discovery,
    [Parameter(Mandatory)][string] $Unit,
    [Parameter(Mandatory)][string] $Integration,
    [Parameter(Mandatory)][string] $Physical,
    [Parameter(Mandatory)][string[]] $Extra
)
$ErrorActionPreference = 'Stop'
function Read-TestEvidence([string]$Path, [switch]$Inventory) {
    $xml = [System.Xml.XmlDocument]::new()
    $xml.XmlResolver = $null
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $reader = [System.Xml.XmlReader]::Create((Resolve-Path -LiteralPath $Path).Path, $settings)
    try { $xml.Load($reader) } finally { $reader.Dispose() }
    $run = $xml.TestRun
    $totals = $run.ResultSummary.Counters
    $rows = @($run.Results.UnitTestResult)
    $allowed = if ($Inventory) { 'Passed','NotExecuted' } else { 'Passed' }
    if ($run.ResultSummary.outcome -ne 'Completed' -or [int]$totals.total -lt 1 -or
        [int]$totals.total -ne $rows.Count -or
        [int]$totals.passed -ne @($rows | Where-Object outcome -eq 'Passed').Count -or
        @($rows | Where-Object { -not $_.testName -or $_.outcome -notin $allowed }).Count) {
        throw 'Relatório incompleto ou com resultado inválido.'
    }
    return $run
}

$inventory = Read-TestEvidence $Discovery -Inventory
$regular = Read-TestEvidence $Unit
$expected = @($inventory.Results.UnitTestResult | Where-Object outcome -eq 'Passed' | ForEach-Object testName)
if (!$expected.Count -or (Compare-Object $expected @($regular.Results.UnitTestResult.testName) -CaseSensitive)) {
    throw 'Os casos regulares divergem do inventário.'
}
$pending = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($row in $inventory.Results.UnitTestResult) {
    if ($row.outcome -eq 'NotExecuted' -and !$pending.Add($row.testName)) {
        throw 'Item de descoberta duplicado.'
    }
}
$declared = $pending.Count
$mandatory = 0
$additional = 0
$methods = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($suite in 'Layout','Identity','Recovery','Operations','Fiscal','Fundamentals','Workload') {
    $result = Read-TestEvidence (Join-Path $Integration "$suite.trx")
    foreach ($case in $result.Results.UnitTestResult) {
        $mandatory++
        # xUnit expands a theory only after its environment prerequisites are met.
        [void]$methods.Add($case.testName.Split('(')[0])
    }
}
foreach ($path in $Extra) {
    $result = Read-TestEvidence $path
    foreach ($case in $result.Results.UnitTestResult) {
        if (!$methods.Add($case.testName.Split('(')[0])) { throw 'Ensaio adicional duplicado.' }
        $additional++
    }
}
foreach ($method in $methods) {
    if (!$pending.Remove($method)) { throw 'Método executado não consta da descoberta.' }
}
# DisposableRecoveryHost deliberately terminates its own process. Require the parent
# to have observed every committed cursor on both legs of each recovery.
$physicalRun = Read-TestEvidence $Physical
$ordinaryRecovery = Read-TestEvidence (Join-Path $Integration 'Recovery.trx')
if (Compare-Object @($ordinaryRecovery.Results.UnitTestResult.testName) @($physicalRun.Results.UnitTestResult.testName) -CaseSensitive) {
    throw 'Recuperação física incompleta.'
}
$markers = [regex]::Matches([string]$physicalRun.ResultSummary.Output.StdOut, '(?m)^KILL24 \d+ (?:cleared|restored) \d+(?=\r?$)') |
    ForEach-Object Value
$required = foreach ($size in 401,850,5001,20000) {
    $last = [int][Math]::Ceiling(($size + 2) / 400.0)
    foreach ($point in @(24,25,($last - 1),$last) | Sort-Object -Unique) {
        if ($point -gt 1 -and $point -le $last) {
            "KILL24 $size cleared $point"
            "KILL24 $size restored $point"
        }
    }
}
if (!$markers -or (Compare-Object $required $markers -CaseSensitive)) { throw 'Interrupções sem comprovação.' }
if (!$pending.Remove('CompreiNoTopo.Tests.Infrastructure.PortfolioBackupTests.DisposableRecoveryHost')) {
    throw 'O auxiliar de interrupção não consta do inventário.'
}
if ($pending.Count) { throw "Descoberta com $($pending.Count) método(s) sem prova." }
[pscustomobject]@{
    discovered = [int]$inventory.ResultSummary.Counters.total
    regular = $expected.Count
    skippedInUnconfiguredRun = $declared
    mandatoryIntegrationCases = $mandatory
    additionalCases = $additional
    isolatedMethods = $methods.Count
    physicalCheckpoints = $markers.Count
    uncovered = $pending.Count
}
