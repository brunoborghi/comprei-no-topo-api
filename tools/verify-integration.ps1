param(
    [Parameter(Mandatory)][string] $EmulatorJar,
    [ValidateSet('All','Layout','Rules','Identity','Recovery','Operations','Fiscal','Fundamentals','Workload','Authority','Distribution','IndexAudit')]
    [string] $Suite = 'All',
    # Grupos que outro job executa. Um grupo novo entra automaticamente no restante.
    [string[]] $Skip = @(),
    # Zero executa a carga inteira. O CI compara os resultados das três partes.
    [ValidateSet(0,1,2,3)][int] $Part = 0,
    [string] $Output = 'artifacts/integration',
    [string] $DistributionFile,
    [ValidateSet('All','Large','Rest')][string] $RecoverySet = 'All'
)
$ErrorActionPreference = 'Stop'
if ($Part -and $Suite -ne 'Workload') { throw 'Use -Part somente com -Suite Workload.' }
if ($RecoverySet -ne 'All' -and $Suite -ne 'Recovery') { throw 'Use -RecoverySet somente com -Suite Recovery.' }
$jar = (Resolve-Path -LiteralPath $EmulatorJar).Path
if ((Get-FileHash -LiteralPath $jar -Algorithm SHA256).Hash -ne '05FC86A1B77FD2C2CB145B54A23755A48FDD990699AFF2916B8D560BFF55867A') {
    throw 'Use o Firestore Emulator 1.23.0 verificado.'
}
$dir = (New-Item -ItemType Directory -Path $Output -Force).FullName
$groups = [ordered]@{
    Layout = @(18591,7)
    Rules = @(18583,11)
    Identity = @(18582,4)
    Recovery = @(18585,9)
    Operations = @(18587,19)
    Fiscal = @(18581,1)
    Fundamentals = @(18631,9)
    Workload = @(18581,8)
    Authority = @(18589,1)
}
# A local, optional replay. The standard CI workload never needs a personal profile.
if ($Suite -in 'Distribution','IndexAudit') {
    if (-not $DistributionFile) { throw 'Informe o histograma agregado em -DistributionFile.' }
    $DistributionFile = (Resolve-Path -LiteralPath $DistributionFile).Path
    $groups.Distribution = @(18588,1)
    $groups.IndexAudit = @(18590,1)
}
function Test-LocalPort([int]$Port) {
    $connection = [Net.Sockets.TcpClient]::new()
    try { $connection.Connect('127.0.0.1',$Port); return $true }
    catch { return $false }
    finally { $connection.Dispose() }
}

foreach ($name in $Skip) { if (-not $groups.Contains($name)) { throw "Grupo desconhecido em -Skip: $name" } }

foreach ($name in $groups.Keys) {
    if ($name -in $Skip) { continue }
    if ($Suite -ne 'All' -and $Suite -ne $name) { continue }
    $port,$minimum = $groups[$name]
    if (Test-LocalPort $port) { throw "Porta $port em uso. O ensaio exige um emulador novo." }
    $settings = @{
        FIRESTORE_EMULATOR_HOST = "127.0.0.1:$port"
        TEST_IDENTITY = '1'
        TEST_BACKUP = '1'
        RECOVERY_24 = '1'
        TEST_OPERATIONS = '1'
        TEST_DIVIDENDS = '1'
        TEST_ISOLATION_24 = '1'
        TEST_IMPORT = '1'
        TEST_TAX_INPUTS = '1'
        ACCEPTANCE_23 = "$dir/23-http.json"
        ACCEPTANCE_BACKUP = $dir
        LEDGER_PAGES_FIXTURE = "$dir/ledger-pages.json"
        E01_REPORT = "$dir/workload.json"
    }
    if ($name -in 'Distribution','IndexAudit') { $settings.E06_DISTRIBUTION = $DistributionFile }
    if ($name -in 'Workload','Distribution') { $settings.REQUIRE_LEDGER_CONVERSION = '1' }
    $old = @{}
    $params = @{
        FilePath = 'java'
        ArgumentList = @('-Xmx1g','-Duser.language=en','-Duser.country=US','-jar',('"'+$jar+'"'),'--host','127.0.0.1','--port',$port)
        RedirectStandardOutput = "$dir/$name-emulator.out"
        RedirectStandardError = "$dir/$name-emulator.err"
        PassThru = $true
    }
    if ($IsWindows) { $params.WindowStyle = 'Hidden' }
    $process = Start-Process @params
    try {
        foreach ($key in $settings.Keys) {
            $old[$key] = [Environment]::GetEnvironmentVariable($key)
            [Environment]::SetEnvironmentVariable($key,$settings[$key])
        }
        $end = [datetime]::UtcNow.AddSeconds(45)
        while (-not (Test-LocalPort $port)) {
            if ($process.HasExited -or [datetime]::UtcNow -gt $end) {
                $reason = Get-Content -LiteralPath "$dir/$name-emulator.err" -Tail 6 -ErrorAction SilentlyContinue
                throw "Falha ao iniciar $name com o Firestore Emulator 1.23.0. Confira o Java 25. $($reason -join ' ')"
            }
            Start-Sleep -Milliseconds 250
        }
        if ($name -eq 'Authority') {
            $python = if ($IsWindows -and (Get-Command uv -ErrorAction SilentlyContinue)) {
                uv python find --offline 3.12
            } else { 'python3' }
            & $python -B -m unittest discover -s tools/authority -v
            if ($LASTEXITCODE -ne 0) { throw 'Falha na conciliação.' }
            & $python -B tools/authority/emulator_test.py -v
            if ($LASTEXITCODE -ne 0) { throw 'Falha no ensaio de corte e reversão.' }
            continue
        }
        if ($name -eq 'Rules') {
            node --test --test-reporter=tap tools/firestore/rules.test.cjs | Tee-Object -FilePath "$dir/rules.tap"
            $report = Get-Content -Raw "$dir/rules.tap"
            if ($LASTEXITCODE -ne 0 -or $report -notmatch "(?m)^# pass $minimum\s*$" -or
                $report -notmatch '(?m)^# skipped 0\s*$') { throw 'Regras de acesso sem validação completa.' }
            continue
        }
        $filter = "Suite=$name"
        $trx = "$name.trx"
        if ($RecoverySet -ne 'All') {
            # O xUnit expõe cada tamanho pelo nome. O complemento inclui casos novos.
            $filter += if ($RecoverySet -eq 'Large') { '&DisplayName~20000' } else { '&DisplayName!~20000' }
            $trx = "Recovery-$RecoverySet.trx"
            $minimum = if ($RecoverySet -eq 'Large') { 1 } else { $minimum - 1 }
        }
        if ($Part) {
            # O grupo 2 recolhe também os novos cenários sem marca.
            $filter += if ($Part -eq 2) { '&Part!=1&Part!=3' } else { "&Part=$Part" }
            $trx = "$name-$Part.trx"
            $minimum = if ($Part -eq 3) { 2 } else { 3 }
        }
        dotnet test CompreiNoTopo.sln -c Release --no-build --filter $filter --results-directory $dir --logger "trx;LogFileName=$trx"
        if ($LASTEXITCODE -ne 0) { throw "Falha em $name." }
        $result = [xml](Get-Content -Raw -LiteralPath "$dir/$trx")
        $counts = $result.TestRun.ResultSummary.Counters
        if ([int]$counts.passed -lt $minimum -or $counts.passed -ne $counts.total) {
            throw "Integrações obrigatórias ausentes, ignoradas ou com falha em $name."
        }
        if ($RecoverySet -ne 'All') {
            $large = @($result.TestRun.Results.UnitTestResult | Where-Object {
                $_.testName -match '\.PortfolioBackupTests\.BackupAndRecovery\(size: 20000\)$'
            })
            if ($large.Count -ne [int]($RecoverySet -eq 'Large')) {
                throw "O teste de recuperação de 20 mil registros não está na partição esperada."
            }
        }
        if ($name -eq 'Distribution') {
            node "$PSScriptRoot/compare-portfolio-distribution.cjs" $DistributionFile $dir "$dir/distribution-blocks-optimized.json"
            if ($LASTEXITCODE -ne 0) { throw 'Distribuição ou resultado divergente.' }
        }
        if ($name -eq 'Workload' -and -not $Part) {
            node "$PSScriptRoot/compare-portfolio-reads.cjs" "$dir/workload.json" "$dir/workload-inclusion.json" "$dir/workload-opening.json" "$dir/workload-ledger.json" "$dir/workload-commands.json" "$dir/workload-blocks.json" "$dir/workload-blocks-commands.json" "$dir/workload-blocks-optimized.json"
            if ($LASTEXITCODE -ne 0) { throw 'Carga de carteira divergente.' }
        }
    } finally {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
        foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key,$old[$key]) }
    }
}
