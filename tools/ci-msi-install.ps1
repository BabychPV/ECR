<#
.SYNOPSIS
    CI-джоба `msi-install (windows)`: РЕАЛЬНА установка MSI на ефемерному
    ранері windows-latest — служби, оновлення з попередньої MSI, WORKER_ENABLED,
    запис режиму Api функціями deploy-ecr.ps1 у справжній реєстр служби.
.DESCRIPTION
    Кроки:
      P. Попередня MSI — артефакт `ecr-msi` останнього прогону з гілки
         dev/integration або main (джоба `msi (windows)` була зелена, бо саме
         вона вивантажує артефакт). Немає — з цієї ж гілки (ранній прогін,
         позначається). Немає й там або версія не нижча за поточну — сценарії
         W3/W3b пропускаються з поясненням, не падають.
      V. tools/verify-msi.ps1 без -StaticOnly: S1–S5, 1, W1, W2, [W3, W3b], 5,
         15, 9, W5 — справжній msiexec, служби EcrApi/EcrWorker.
      D1. deploy-ecr.ps1 -WhatIf (типово і -DisableWorker): план передає
         WORKER_ENABLED=1/0 і записує Mode=Database/Executor=Worker або
         Executor=InProcess. SQL не потрібен: під -WhatIf скрипт sqlcmd не
         кличе (контракт скрипта; заглушка sqlcmd, якщо його нема, це й
         перевіряє — виклик дав би код 97).
      D2. Функції кроку 5 deploy-ecr.ps1 (вирізані з файлу парсером, як у
         DeployWorkerModeTests) проти СПРАВЖНЬОГО реєстру встановленої служби:
         EcrWorker є → Environment EcrApi має Mode=Database, Executor=Worker;
         після REINSTALL WORKER_ENABLED=0 служби нема → Executor=InProcess,
         Mode=Quartz; чужі записи Environment лишаються.
      D4. Set-BootstrapSecretFile (L10-02): власник Administrators, захищений ACL.
      D5. L10-04: ключ служби з паролем SQL — лише SYSTEM і Administrators.
      D3. (довідково, не падає) Чи переживає Environment EcrApi оновлення
         попередньої MSI поточною без повторного deploy-ecr.ps1.
    ⚠ Чого тут НЕМАЄ: старту служб (SQL на ранері немає, SERVICE_ACCOUNT
    порожній → служби зареєстровані, але не стартують, §1.4); повного прогону
    deploy-ecr.ps1 без -WhatIf (потребує SQL Server і схеми); /health.
.NOTES
    ⛔ Встановлює і видаляє службу. Лише на ефемерному ранері CI
    (GITHUB_ACTIONS=true) — інакше відмова.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $MsiDir,
    [Parameter(Mandatory)] [string] $LogDir,
    [string] $PreviousMsiPath,
    [switch] $DiscoverPrevious
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ($env:GITHUB_ACTIONS -ne 'true') {
    throw 'ci-msi-install.ps1 встановлює і видаляє службу — лише на ефемерному ранері CI (GITHUB_ACTIONS=true). Руками — tools/verify-msi.ps1 на тестовій машині.'
}

$root = Split-Path $PSScriptRoot -Parent
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$LogDir = (Resolve-Path $LogDir).Path

$results = [System.Collections.Generic.List[object]]::new()
function Add-Result([string] $case, [string] $result) {
    $results.Add([pscustomobject]@{ Case = $case; Result = $result })
    Write-Host "  [$result] $case"
}
function Test-Case([string] $name, [scriptblock] $body) {
    try { & $body | Out-Null; Add-Result $name 'PASS' }
    catch { Add-Result $name "FAIL: $_" }
}

function Get-MsiVersion([string] $path) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    try {
        $db = $installer.OpenDatabase($path, 0)
        $view = $db.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = 'ProductVersion'")
        [void] $view.Execute()
        $record = $view.Fetch()
        $value = $record.StringData(1)
        [void] $view.Close()
        return [version] $value
    }
    finally {
        $view = $null; $db = $null
        [System.Runtime.InteropServices.Marshal]::ReleaseComObject($installer) | Out-Null
        [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    }
}

function Invoke-Msi([string] $arguments) {
    $p = Start-Process msiexec -ArgumentList $arguments -Wait -PassThru -WorkingDirectory $LogDir
    if ($p.ExitCode -notin 0, 3010) { throw "msiexec $arguments → $($p.ExitCode)" }
}

# ── Поточна MSI ──────────────────────────────────────────────────────────
$msi = Get-ChildItem $MsiDir -Filter '*.msi' -Recurse | Select-Object -First 1
if (-not $msi) { throw "MSI не знайдено в $MsiDir (артефакт ecr-msi джоби msi (windows))" }
$msiPath = $msi.FullName
$currentVersion = Get-MsiVersion $msiPath
Write-Host "Поточна MSI: $msiPath, версія $currentVersion"

# ── P. Попередня MSI ─────────────────────────────────────────────────────
<#
    L10-10 (AUDIT-2026-10-03 §1J): вибір артефакту `ecr-msi` для оновлення.
    ⛔ Ім'я гілки — не доказ походження: PR з форку з гілкою `main` чи
    `dev/integration` дає прогін у ЦЬОМУ репозиторії з тим самим head_branch, і
    його MSI ставилася б на ранер як «попередній реліз». Тому беремо лише
    прогони, чий head-репозиторій — цей (`workflow_run.head_repository_id`
    дорівнює `GITHUB_REPOSITORY_ID`). Немає id — нічого не беремо (не вгадуємо).
    Порядок: найновіший dev/integration|main; інакше — найновіший тієї ж гілки.
#>
function Select-PreviousMsiArtifact {
    param([object[]] $Artifacts, [string] $RepositoryId, [string] $RunId, [string] $OwnBranch)
    if (-not $RepositoryId) { return $null }
    $all = @($Artifacts |
        Where-Object { $_ -and -not $_.expired -and $_.workflow_run -and
            "$($_.workflow_run.id)" -ne "$RunId" -and
            "$($_.workflow_run.head_repository_id)" -eq "$RepositoryId" } |
        Sort-Object created_at -Descending)
    $pick = $all | Where-Object { $_.workflow_run.head_branch -in 'dev/integration', 'main' } | Select-Object -First 1
    if (-not $pick -and $OwnBranch) {
        $pick = $all | Where-Object { $_.workflow_run.head_branch -eq $OwnBranch } | Select-Object -First 1
    }
    return $pick
}

function Find-PreviousMsi {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { Write-Host '  gh на ранері немає — попередню MSI не шукаю.'; return $null }
    if (-not $env:GH_TOKEN) { Write-Host '  GH_TOKEN не задано — попередню MSI не шукаю.'; return $null }
    $repo = $env:GITHUB_REPOSITORY

    $raw = & gh api "repos/$repo/actions/artifacts?name=ecr-msi&per_page=100"
    if ($LASTEXITCODE) { Write-Host "  gh api artifacts → код $LASTEXITCODE — попередню MSI не шукаю."; return $null }
    $own = if ($env:GITHUB_HEAD_REF) { $env:GITHUB_HEAD_REF } else { $env:GITHUB_REF_NAME }
    $pick = Select-PreviousMsiArtifact -Artifacts (($raw -join "`n") | ConvertFrom-Json).artifacts `
        -RepositoryId $env:GITHUB_REPOSITORY_ID -RunId $env:GITHUB_RUN_ID -OwnBranch $own
    if (-not $pick) { Write-Host '  Артефакту ecr-msi з іншого прогону цього репозиторію немає (dev/integration, main, ця гілка) — W3/W3b пропущено.'; return $null }
    $label = if ($pick.workflow_run.head_branch -in 'dev/integration', 'main') { "гілка $($pick.workflow_run.head_branch)" }
        else { "⚠ НЕ реліз dev/integration/main: ранній прогін тієї самої гілки $own (dev/integration і main артефакту ecr-msi ще не мають)" }

    $runId = $pick.workflow_run.id
    # Поза $LogDir: той вивантажується при падінні, а MSI там зайва.
    $dest = Join-Path ([System.IO.Path]::GetTempPath()) "ecr-msi-previous-$runId"
    & gh run download $runId -R $repo -n ecr-msi -D $dest
    if ($LASTEXITCODE) { Write-Host "  gh run download $runId → код $LASTEXITCODE — W3/W3b пропущено."; return $null }
    $file = Get-ChildItem $dest -Filter '*.msi' -Recurse | Select-Object -First 1
    if (-not $file) { Write-Host "  В артефакті прогону $runId немає .msi — W3/W3b пропущено."; return $null }
    Write-Host "  Попередня MSI: прогін $runId ($label, $($pick.workflow_run.head_sha)), https://github.com/$repo/actions/runs/$runId"
    return $file.FullName
}

Write-Host '── P. Попередня MSI'
if (-not $PreviousMsiPath -and $DiscoverPrevious) { $PreviousMsiPath = Find-PreviousMsi }
if ($PreviousMsiPath) {
    $previousVersion = Get-MsiVersion $PreviousMsiPath
    Write-Host "  Версія попередньої: $previousVersion"
    if ($previousVersion -ge $currentVersion) {
        # MajorUpgrade блокує пониження, а однакова версія — не оновлення.
        Write-Host "  Попередня ($previousVersion) не нижча за поточну ($currentVersion) — це не оновлення; W3/W3b пропущено."
        $PreviousMsiPath = $null
    }
}
if (-not $PreviousMsiPath) { Add-Result 'P. Оновлення з попередньої MSI (W3/W3b, D3)' 'SKIP: попередньої MSI немає або вона не нижча — див. лог вище' }

# ── V. verify-msi.ps1 без -StaticOnly ───────────────────────────────────
Write-Host '── V. verify-msi.ps1 (повний режим)'
$verifyArgs = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'verify-msi.ps1'), '-MsiPath', $msiPath, '-LogDir', $LogDir)
if ($PreviousMsiPath) { $verifyArgs += @('-PreviousMsiPath', $PreviousMsiPath) }
& pwsh @verifyArgs
Add-Result 'V. verify-msi.ps1 (S1–S5, 1, W1, W2, W3/W3b за наявності попередньої, 5, 15, 9, W5)' $(if ($LASTEXITCODE) { "FAIL: код $LASTEXITCODE (таблиця вище)" } else { 'PASS' })

# Після verify-msi продукт знято (9, W5). Якщо ні — прибрати, щоб D-кроки
# стартували з чистої машини.
if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Invoke-Msi "/x `"$msiPath`" /qn /l*v cleanup-v.log" }

# ── D1. deploy-ecr.ps1 -WhatIf ──────────────────────────────────────────
Write-Host '── D1. deploy-ecr.ps1 -WhatIf'
$deploy = Join-Path $root 'tools\deploy-ecr.ps1'
if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) {
    $stub = Join-Path $LogDir 'sqlcmd-stub'
    New-Item -ItemType Directory -Force -Path $stub | Out-Null
    Set-Content -Path (Join-Path $stub 'sqlcmd.cmd') -Encoding ascii -Value "@echo sqlcmd stub: -WhatIf must not call sqlcmd 1>&2`r`n@exit /b 97"
    $env:PATH = "$stub;$env:PATH"
    Write-Host '  sqlcmd на ранері немає — заглушка з кодом 97 (лише щоб пройти передумову кроку 1; -WhatIf не має її викликати).'
}
$cert = New-SelfSignedCertificate -Subject 'CN=ecr-ci-dataprotection' -CertStoreLocation 'Cert:\LocalMachine\My' -KeyExportPolicy Exportable
try {
    $cases = @(
        # D14-08: транспорт обирається ЯВНО — без -HttpsThumbprint/-BehindHttpsProxy/-AllowHttp скрипт зупиняється,
        # тож кожен випадок його задає (CI-стенд — -AllowHttp; D1c — HTTPS зі справжнім сертифікатом ранера).
        @{ Name = 'D1a. -WhatIf типово: WORKER_ENABLED=1, Mode=Database, Executor=Worker'; Extra = @('-AllowHttp')
           Must = @('WORKER_ENABLED=1', 'ECR_Jobs__Queue__Mode=Database', 'ECR_Jobs__Recalculation__Executor=Worker', 'ASPNETCORE_URLS = http://+:5000', 'DB_SERVER="ci-no-sql"', 'DB_NAME="EcrCi"')
           MustNot = @('WORKER_ENABLED=0', 'ECR_Jobs__Recalculation__Executor=InProcess') },
        @{ Name = 'D1b. -WhatIf -DisableWorker: WORKER_ENABLED=0, Executor=InProcess'; Extra = @('-DisableWorker', '-AllowHttp')
           Must = @('WORKER_ENABLED=0', 'ECR_Jobs__Recalculation__Executor=InProcess')
           MustNot = @('WORKER_ENABLED=1', 'ECR_Jobs__Recalculation__Executor=Worker') },
        @{ Name = 'D1c. -WhatIf -HttpsThumbprint: ASPNETCORE_URLS=https, RequireHttps=true'; Extra = @('-HttpsThumbprint', $cert.Thumbprint)
           Must = @('ASPNETCORE_URLS = https://+:5000', 'ECR_Auth__RequireHttps = true')
           MustNot = @('ASPNETCORE_URLS = http://', 'ECR_Auth__RequireHttps = false') }
    )
    $i = 0
    foreach ($case in $cases) {
        $i++
        Test-Case $case.Name {
            $log = Join-Path $LogDir "deploy-whatif-$i.log"
            $extra = [string[]] $case.Extra
            $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
            try {
                $out = & pwsh -NoProfile -File $deploy -SqlInstance 'ci-no-sql' -Database 'EcrCi' -MsiPath $msiPath `
                    -DataProtectionThumbprint $cert.Thumbprint -WhatIf @extra 2>&1 | Out-String
                $code = $LASTEXITCODE
            }
            finally { $ErrorActionPreference = $eap }
            Set-Content -Path $log -Value $out -Encoding utf8
            if ($code) { throw "deploy-ecr.ps1 -WhatIf → код $code (див. $log)" }
            foreach ($s in $case.Must) { if (-not $out.Contains($s)) { throw "у плані немає '$s' (див. $log)" } }
            foreach ($s in $case.MustNot) { if ($out.Contains($s)) { throw "у плані є '$s' (див. $log)" } }
            if (Get-Service EcrApi -ErrorAction SilentlyContinue) { throw '-WhatIf встановив службу EcrApi' }
        }
    }
}
finally { Remove-Item "Cert:\LocalMachine\My\$($cert.Thumbprint)" -ErrorAction SilentlyContinue }

# ── D2. Функції кроку 5 deploy-ecr.ps1 проти справжнього реєстру ──────────
Write-Host '── D2. Режим Api (функції deploy-ecr.ps1) у реєстрі встановленої служби'
$tokens = $null; $errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($deploy, [ref] $tokens, [ref] $errors)
if ($errors.Count) { throw "deploy-ecr.ps1 не парситься: $($errors[0].Message)" }
foreach ($name in 'Resolve-JobExecutionConfig', 'Merge-ServiceEnvironmentEntry', 'Set-ServiceEnvironmentVariable',
        'Remove-ServiceEnvironmentEntry', 'Remove-ServiceEnvironmentVariable', 'Get-ConfiguredValue') {
    $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
    if (-not $fn) { throw "у deploy-ecr.ps1 немає функції $name — перевірку D2 треба оновити" }
    . ([scriptblock]::Create($fn.Extent.Text))
}

$apiKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi'
$configPath = Join-Path $env:ProgramData 'ECR\config\appsettings.Production.json'
function Get-ApiEnvironment {
    $prop = Get-ItemProperty -Path $apiKey -Name Environment -ErrorAction SilentlyContinue
    if (-not $prop) { return , @() }
    return , @($prop.Environment)
}
# ⚠ Копія ЦИКЛУ кроку 5 deploy-ecr.ps1 (рядки після «Режим перерахунку EcrApi»):
# сам цикл — шість рядків, рішення і запис — справжні функції скрипта. Основний
# потік скрипта без -WhatIf тут не запускається: він вимагає SQL Server.
function Invoke-DeployJobModeStep {
    $workerEnabled = [bool] (Get-Service -Name EcrWorker -ErrorAction SilentlyContinue)
    $decision = Resolve-JobExecutionConfig -WorkerEnabled $workerEnabled `
        -FileMode (Get-ConfiguredValue -Path $configPath -Keys 'Jobs', 'Queue', 'Mode') `
        -FileExecutor (Get-ConfiguredValue -Path $configPath -Keys 'Jobs', 'Recalculation', 'Executor')
    foreach ($name in $decision.Set.Keys) { Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name -Value $decision.Set[$name] }
    foreach ($name in $decision.Remove) { Remove-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name $name }
}
function Assert-Environment([string[]] $must, [string[]] $mustNot) {
    $environment = Get-ApiEnvironment
    Write-Host "    Environment EcrApi: $($environment -join ' | ')"
    foreach ($s in $must) { if ($environment -notcontains $s) { throw "у Environment EcrApi немає '$s' (є: $($environment -join ', '))" } }
    foreach ($s in $mustNot) { if ($environment -contains $s) { throw "у Environment EcrApi є '$s'" } }
}

try {
    Test-Case 'D2a. Служба EcrWorker є (установка типово) → Environment EcrApi: Mode=Database, Executor=Worker' {
        Invoke-Msi "/i `"$msiPath`" /qn /l*v d2a.log"
        if (-not (Get-Service EcrWorker -ErrorAction SilentlyContinue)) { throw 'EcrWorker немає після установки типово' }
        # Чужий запис, як його пише крок 4 скрипта, — має пережити крок 5.
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ASPNETCORE_URLS' -Value 'http://+:5000'
        Invoke-DeployJobModeStep
        Assert-Environment @('ECR_Jobs__Queue__Mode=Database', 'ECR_Jobs__Recalculation__Executor=Worker', 'ASPNETCORE_URLS=http://+:5000') `
            @('ECR_Jobs__Recalculation__Executor=InProcess')
    }

    Test-Case 'D2b. REINSTALL WORKER_ENABLED=0 → служби нема → Executor=InProcess, Mode=Quartz' {
        Invoke-Msi "/i `"$msiPath`" /qn /l*v d2b.log REINSTALL=ALL REINSTALLMODE=vomus WORKER_ENABLED=0"
        if (Get-Service EcrWorker -ErrorAction SilentlyContinue) { throw 'EcrWorker лишився після WORKER_ENABLED=0' }
        Invoke-DeployJobModeStep
        Assert-Environment @('ECR_Jobs__Recalculation__Executor=InProcess', 'ECR_Jobs__Queue__Mode=Quartz', 'ASPNETCORE_URLS=http://+:5000') `
            @('ECR_Jobs__Recalculation__Executor=Worker', 'ECR_Jobs__Queue__Mode=Database')
    }
}
finally {
    if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Invoke-Msi "/x `"$msiPath`" /qn /l*v d2x.log" }
}

# ── D4. Set-BootstrapSecretFile (L10-02): власник і ACL до запису пароля ──
Write-Host '── D4. Файл bootstrap-пароля: власник Administrators, захищений ACL'
$fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Set-BootstrapSecretFile' }, $true)
if (-not $fn) { throw 'у deploy-ecr.ps1 немає функції Set-BootstrapSecretFile — перевірку D4 треба оновити' }
. ([scriptblock]::Create($fn.Extent.Text))
Test-Case 'D4. bootstrap.secret: підкладений файл замінено, власник BA, ACL лише служба (Read,Delete) і BA' {
    $folder = Join-Path ([System.IO.Path]::GetTempPath()) "ecr-d4-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $folder | Out-Null
    try {
        Set-Content -Path (Join-Path $folder 'bootstrap.secret') -Value 'planted' -NoNewline
        Set-BootstrapSecretFile -ConfigFolder $folder -Password 'D4-Sentinel' -Principal 'NT AUTHORITY\SYSTEM'
        $path = Join-Path $folder 'bootstrap.secret'
        if ((Get-Content -LiteralPath $path -Raw) -ne 'D4-Sentinel') { throw 'у файлі не той пароль' }
        $acl = Get-Acl -LiteralPath $path
        $owner = ([System.Security.Principal.NTAccount] $acl.Owner).Translate([System.Security.Principal.SecurityIdentifier]).Value
        if ($owner -ne 'S-1-5-32-544') { throw "власник $($acl.Owner), очікували BUILTIN\Administrators" }
        if (-not $acl.AreAccessRulesProtected) { throw 'ACL успадковується' }
        $rules = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
        $foreign = @($rules | Where-Object { $_.IdentityReference.Value -notin 'S-1-5-18', 'S-1-5-32-544' })
        if ($foreign) { throw "зайві ACE: $(($foreign | ForEach-Object { $_.IdentityReference.Value }) -join ', ')" }
    }
    finally { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
}

# ── D5. Ключ служби з паролем SQL у Environment (L10-04, D-282) ─────────
Write-Host '── D5. Ключ служби закрито від Users, служба й запис Environment працюють'
foreach ($name in 'Test-ConnectionStringHasPassword', 'Protect-ServiceRegistryKey') {
    $fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true)
    if (-not $fn) { throw "у deploy-ecr.ps1 немає функції $name — перевірку D5 треба оновити" }
    . ([scriptblock]::Create($fn.Extent.Text))
}
Test-Case 'D5a. Test-ConnectionStringHasPassword: SQL-логін — так, Windows — ні' {
    if (-not (Test-ConnectionStringHasPassword 'Server=s;Database=d;User ID=u;Password="p;x=1"')) { throw 'пароль не розпізнано' }
    if (Test-ConnectionStringHasPassword 'Server=s;Database=d;Integrated Security=True') { throw 'Windows-автентифікацію сприйнято як пароль' }
}
try {
    Test-Case 'D5b. Protect-ServiceRegistryKey: лише SYSTEM і Administrators, служба доступна через SCM' {
        Invoke-Msi "/i `"$msiPath`" /qn /l*v d5.log"
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_ConnectionStrings__Ecr' -Value 'Server=s;Database=d;User ID=u;Password=D5-Sentinel'
        Protect-ServiceRegistryKey -ServiceName 'EcrApi'
        $acl = Get-Acl -Path $apiKey
        if (-not $acl.AreAccessRulesProtected) { throw 'ACL ключа успадковується' }
        $foreign = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) |
            Where-Object { $_.IdentityReference.Value -notin 'S-1-5-18', 'S-1-5-32-544' })
        if ($foreign) { throw "зайві ACE: $(($foreign | ForEach-Object { $_.IdentityReference.Value }) -join ', ')" }
        if (-not (Get-Service EcrApi -ErrorAction SilentlyContinue)) { throw 'Get-Service EcrApi не бачить службу' }
        if (-not (Get-CimInstance Win32_Service -Filter "Name='EcrApi'")) { throw 'WMI не бачить службу' }
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_CI_After' -Value 'ok'
        if ((Get-ApiEnvironment) -notcontains 'ECR_CI_After=ok') { throw 'запис Environment після захисту не вдався' }
    }

    # N5-04: ключ EcrWorker читає сам EcrApi (RecalculationWorkerProbe) — ACE ReadKey лише для
    # облікового запису служби, жодного Users. Раннер без gMSA: «обліковий запис служби» тут — поточний користувач.
    Test-Case 'D5d. Protect-ServiceRegistryKey -ReadAccount: ключ EcrWorker читає обліковий запис служби, Users — ні' {
        $workerKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\EcrWorker'
        if (-not (Test-Path $workerKey)) { throw 'ключа EcrWorker немає після установки' }
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        Protect-ServiceRegistryKey -ServiceName 'EcrWorker' -ReadAccount $identity.Name
        $acl = Get-Acl -Path $workerKey
        if (-not $acl.AreAccessRulesProtected) { throw 'ACL ключа EcrWorker успадковується' }
        $rules = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
        $reader = @($rules | Where-Object { $_.IdentityReference.Value -eq $identity.User.Value })
        if (-not $reader) { throw "немає ACE для облікового запису служби $($identity.Name)" }
        # KEY_READ = 0x20019: саме з ним Registry.OpenSubKey(name) відкриває ключ у RecalculationWorkerProbe.
        if (-not ($reader | Where-Object { ([int] $_.RegistryRights -band 0x20019) -eq 0x20019 })) { throw "ACE облікового запису служби без KEY_READ: $($reader.RegistryRights)" }
        $foreign = @($rules | Where-Object { $_.IdentityReference.Value -notin 'S-1-5-18', 'S-1-5-32-544', $identity.User.Value })
        if ($foreign) { throw "зайві ACE: $(($foreign | ForEach-Object { $_.IdentityReference.Value }) -join ', ')" }
    }
}
finally {
    if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Invoke-Msi "/x `"$msiPath`" /qn /l*v d5x.log" }
    if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Add-Result 'D5c. Видалення після захисту ключа' 'FAIL: служба лишилась' }
}

# ── D6. Ролі БД (D-602): справжній msiexec, дія EcrDbRoles на LocalDB ───
<#
    Схема ECR тут не розгортається (потрібен повний SQL Server): база EcrCiRoles отримує ЗАГЛУШКИ рівно тих об'єктів,
    які називає згенерований скрипт ролей (послідовності, TVP, процедури, функції, схема arc), — дія перевіряє лише
    права, не поведінку об'єктів. Стара база EcrCiLegacy — чотири таблиці AF_* і зайва dbo.Other. Сервер — ІМЕНОВАНИЙ
    КАНАЛ екземпляра LocalDB (не «(localdb)\…»): відкладена дія з Impersonate=yes іде в процесі служби msiexec під
    обліковим записом ранера, і API LocalDB там не потрібен. Обліковий запис служби — тимчасовий локальний користувач
    ранера з випадковим паролем (SERVICE_PASSWORD прихований у журналі MSI; служби не стартують), скрипт сам створює
    йому логін FROM WINDOWS.
#>
Write-Host '── D6. Ролі БД (D-602): EcrDbRoles на LocalDB'
$rolesSql = [IO.File]::ReadAllText((Join-Path $root 'installer\Ecr.Installer\DbRoles\ecr-db-roles.sql'), [Text.Encoding]::UTF8)
$wanted = [regex]::Matches($rolesSql, "\(N''(\w+)'', N''(\w+)'', N''([\w.]+)'', N''(\w+)'', ''([GD])''\)") |
    ForEach-Object { [pscustomobject]@{ Kind = $_.Groups[1].Value; Name = $_.Groups[3].Value; Perm = $_.Groups[4].Value; State = $_.Groups[5].Value } }
# Encrypt=false: LocalDB не підтримує шифрування ("does not support encryption" / обрив pre-login по каналу).
$helper = Join-Path $LogDir 'ci-sql.ps1'
Set-Content -Path $helper -Encoding ascii -Value @'
param([string] $Server, [string] $Database, [string] $File)
$ErrorActionPreference = 'Stop'
$c = New-Object System.Data.SqlClient.SqlConnection "Data Source=$Server;Initial Catalog=$Database;Integrated Security=true;Encrypt=false"
$c.Open()
try { foreach ($batch in ([IO.File]::ReadAllText($File) -split "(?m)^GO\r?$")) { if ($batch.Trim()) { $cmd = $c.CreateCommand(); $cmd.CommandText = $batch; $r = $cmd.ExecuteScalar(); if ($null -ne $r) { [Console]::Out.WriteLine($r) } } } }
finally { $c.Dispose() }
'@
$sqlN = 0
function Invoke-CiSql([string] $Database, [string] $Sql) {
    $script:sqlN++
    $file = Join-Path $LogDir "ci-sql-$script:sqlN.sql"
    Set-Content -Path $file -Value $Sql -Encoding utf8
    $out = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $helper -Server $script:pipe -Database $Database -File $file 2>&1
    if ($LASTEXITCODE) { throw "SQL ($Database, $file) → код ${LASTEXITCODE}: $out" }
    return $out
}
# Аргументи містять SERVICE_PASSWORD — у повідомлення про збій вони не йдуть.
function Invoke-MsiQuiet([string] $arguments) {
    $p = Start-Process msiexec -ArgumentList $arguments -Wait -PassThru -WorkingDirectory $LogDir
    if ($p.ExitCode -notin 0, 3010) { throw "msiexec → $($p.ExitCode) (журнал у $LogDir)" }
}
$account = "$env:COMPUTERNAME\ecrci-svc"
$accountPassword = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(18)) + 'a1!A'
$rolesArgs = { param($db) "DB_SERVER=`"$script:pipe`" DB_NAME=`"$db`" LEGACY_DB=`"EcrCiLegacy`" DB_TRUST_SERVER_CERTIFICATE=1 SERVICE_ACCOUNT=`"$account`" SERVICE_PASSWORD=`"$accountPassword`" WORKER_ENABLED=0" }
try {
    if (-not (Get-Command sqllocaldb -ErrorAction SilentlyContinue)) { throw 'sqllocaldb немає на ранері (крок «SQL Server LocalDB» джоби msi-install)' }
    New-LocalUser -Name 'ecrci-svc' -Password (ConvertTo-SecureString $accountPassword -AsPlainText -Force) -PasswordNeverExpires | Out-Null
    # LocalDB зупиняється сама після кількох хвилин простою (крок джоби стартував її задовго до D6), а канал
    # змінюється при кожному старті: «No process is on the other end of the pipe». Тому старт — тут, канал — після нього.
    & sqllocaldb start MSSQLLocalDB | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sqllocaldb start MSSQLLocalDB: код $LASTEXITCODE" }
    $info = (& sqllocaldb info MSSQLLocalDB) -join "`n"
    $script:pipe = [regex]::Match($info, 'np:\\\\\.\\pipe\\[^\s]+').Value
    if (-not $script:pipe) { throw "немає каналу екземпляра MSSQLLocalDB: $info" }
    $stubs = [System.Collections.Generic.List[string]]::new()
    foreach ($schema in @($wanted | Where-Object Kind -ne 'TABLE' | ForEach-Object { if ($_.Kind -eq 'SCHEMA') { $_.Name } else { $_.Name.Split('.')[0] } } | Sort-Object -Unique)) {
        $stubs.Add("IF SCHEMA_ID(N'$schema') IS NULL EXEC (N'CREATE SCHEMA [$schema]');")
    }
    foreach ($w in @($wanted | Where-Object { $_.Kind -notin 'TABLE', 'SCHEMA' })) {
        $stubs.Add($(switch ($w.Kind) {
            'SEQUENCE' { "CREATE SEQUENCE $($w.Name) AS bigint;" }
            'TYPE' { "CREATE TYPE $($w.Name) AS TABLE (x int);" }
            'PROCEDURE' { "CREATE PROCEDURE $($w.Name) AS RETURN 0;" }
            'FUNCTION' { "CREATE FUNCTION $($w.Name)() RETURNS int AS BEGIN RETURN 0 END;" }
            'TVF' { "CREATE FUNCTION $($w.Name)() RETURNS TABLE AS RETURN SELECT 1 AS x;" }
        }))
    }
    Invoke-CiSql 'master' "CREATE DATABASE EcrCiRoles;`nGO`nCREATE DATABASE EcrCiLegacy;`nGO`nCREATE DATABASE EcrCiEmpty;" | Out-Null
    Invoke-CiSql 'EcrCiRoles' ($stubs -join "`nGO`n") | Out-Null
    $legacyTables = @($wanted | Where-Object Kind -eq 'TABLE' | ForEach-Object Name) + 'dbo.Other'
    Invoke-CiSql 'EcrCiLegacy' (($legacyTables | ForEach-Object { "CREATE TABLE $_ (Id int);" }) -join "`n") | Out-Null
    $roleCount = "SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'{0}');"
    $memberCount = "SELECT COUNT(*) FROM sys.database_role_members WHERE role_principal_id = DATABASE_PRINCIPAL_ID(N'{0}') AND member_principal_id = DATABASE_PRINCIPAL_ID(N'$account');"

    Test-Case 'D6a. Установка з DB_SERVER: ecr_service = рівно перелік, ecr_legacy_reader = 4 SELECT, служба — член обох' {
        Invoke-MsiQuiet "/i `"$msiPath`" /qn /l*v d6a.log $(& $rolesArgs 'EcrCiRoles')"
        $log = Get-Content (Join-Path $LogDir 'd6a.log') -Raw
        if ($log -notmatch 'ECR-DB-ROLES: OK, changes = [1-9]') { throw 'у d6a.log немає «ECR-DB-ROLES: OK, changes = N>0»' }
        $service = @($wanted | Where-Object Kind -ne 'TABLE').Count
        if ([int](Invoke-CiSql 'EcrCiRoles' ($roleCount -f 'ecr_service')) -ne $service) { throw "ecr_service: прав не $service" }
        if ([int](Invoke-CiSql 'EcrCiLegacy' ($roleCount -f 'ecr_legacy_reader')) -ne 4) { throw 'ecr_legacy_reader: прав не 4' }
        if ([int](Invoke-CiSql 'EcrCiRoles' ($memberCount -f 'ecr_service')) -ne 1) { throw "$account не член ecr_service" }
        if ([int](Invoke-CiSql 'EcrCiLegacy' ($memberCount -f 'ecr_legacy_reader')) -ne 1) { throw "$account не член ecr_legacy_reader" }
        # Огляд #1200: членами стають і віртуальні облікові записи встановлених служб (локальний SQL) — живий випадок
        # NT SERVICE\EcrWorker, що читає таблиці старої бази.
        # (D6 ставить WORKER_ENABLED=0, тож тут — EcrApi; той самий шлях коду дає NT SERVICE\EcrWorker, коли служба є.)
        foreach ($virtual in @('EcrApi', 'EcrWorker' | Where-Object { Get-Service $_ -ErrorAction SilentlyContinue } | ForEach-Object { "NT SERVICE\$_" })) {
            $q = "SELECT COUNT(*) FROM sys.database_role_members m JOIN sys.database_principals u ON u.principal_id = m.member_principal_id WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(N'{0}') AND u.sid = SUSER_SID(N'$virtual');"
            if ([int](Invoke-CiSql 'EcrCiLegacy' ($q -f 'ecr_legacy_reader')) -ne 1) { throw "$virtual не член ecr_legacy_reader" }
            if ([int](Invoke-CiSql 'EcrCiRoles' ($q -f 'ecr_service')) -ne 1) { throw "$virtual не член ecr_service" }
        }
    }

    Test-Case 'D6b. Повторна установка (оновлення тієї ж версії) — 0 змін' {
        Invoke-MsiQuiet "/i `"$msiPath`" /qn /l*v d6b.log $(& $rolesArgs 'EcrCiRoles')"
        $log = Get-Content (Join-Path $LogDir 'd6b.log') -Raw
        if ($log -notmatch 'ECR-DB-ROLES: OK, changes = 0\.') { throw 'у d6b.log немає «ECR-DB-ROLES: OK, changes = 0.»' }
    }
    if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Invoke-Msi "/x `"$msiPath`" /qn /l*v d6x.log" }

    Test-Case 'D6c. База без схеми — установка падає з причиною в журналі й відкочується' {
        $p = Start-Process msiexec -ArgumentList "/i `"$msiPath`" /qn /l*v d6c.log $(& $rolesArgs 'EcrCiEmpty')" -Wait -PassThru -WorkingDirectory $LogDir
        if ($p.ExitCode -ne 1603) { throw "msiexec → $($p.ExitCode), очікували 1603" }
        $log = Get-Content (Join-Path $LogDir 'd6c.log') -Raw
        if ($log -notmatch 'ECR-DB-ROLES: FAILED - .*has no') { throw 'у d6c.log немає «ECR-DB-ROLES: FAILED … has no …»' }
        if (Get-Service EcrApi -ErrorAction SilentlyContinue) { throw 'служба EcrApi лишилась після відкату' }
    }
}
catch { Add-Result 'D6. Ролі БД (підготовка)' "FAIL: $_" }
finally {
    if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Invoke-Msi "/x `"$msiPath`" /qn /l*v d6x2.log" }
    Remove-LocalUser -Name 'ecrci-svc' -ErrorAction SilentlyContinue
}

# ── D3. (довідково) Environment EcrApi після оновлення без deploy-ecr.ps1 ──
if ($PreviousMsiPath) {
    Write-Host '── D3. (довідково) Environment EcrApi після оновлення попередньої MSI поточною'
    try {
        Invoke-Msi "/i `"$PreviousMsiPath`" /qn /l*v d3a.log"
        Set-ServiceEnvironmentVariable -ServiceName 'EcrApi' -Name 'ECR_CI_Marker' -Value 'survives'
        Invoke-Msi "/i `"$msiPath`" /qn /l*v d3b.log"
        $survived = (Get-ApiEnvironment) -contains 'ECR_CI_Marker=survives'
        Add-Result 'D3. (довідково) Environment EcrApi пережив оновлення MSI без повторного deploy-ecr.ps1' $(if ($survived) { 'INFO: так' } else { 'INFO: НІ — після оновлення MSI треба повторити deploy-ecr.ps1 (рядок підключення, режим Api)' })
    }
    catch { Add-Result 'D3. (довідково) Environment після оновлення' "INFO: не виміряно — $_" }
    finally {
        if (Get-Service EcrApi -ErrorAction SilentlyContinue) { Invoke-Msi "/x `"$msiPath`" /qn /l*v d3x.log" }
    }
}

Write-Host ''
$results | Format-Table -AutoSize -Wrap | Out-String -Width 400 | Write-Host
if ($results.Result -match '^FAIL') { exit 1 }
