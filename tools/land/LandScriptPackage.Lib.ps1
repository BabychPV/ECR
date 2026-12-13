# tools/land/LandScriptPackage.Lib.ps1
# integ-ms-builders-script (P-1124-1, людина 13.12 варіант A): збирачі публікують методології ОДРАЗУ на ECR Script - без
# формульних дій і без ключа Calculations:FormulaEngineAuthoring:Enabled. Тексти - вивід наявного конвертера
# (Ecr.MethodologyScriptMigration convert + Apply-LandScriptUnits) для формульних версій старого шляху збирача; паритет із
# формулами доведено інструментом `parity` (0 розбіжностей) - маніфест parity-verified.json тримає SHA-256 кожного тексту.
# Текст, що не збігається з маніфестом, - відмова (правлений руками або пошкоджений; новий текст - новий доказ паритету).
# Чисті функції (Pester: tools/tests/LandScriptPackage.Tests.ps1).

function Get-LandScriptSha {
    <# SHA-256 (hex, малі літери) тексту так, як його рахує сервер (ScriptCompiler.Hash): CRLF/CR -> LF, UTF-8 без BOM. #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Text)
    $normalized = $Text.Replace("`r`n", "`n").Replace("`r", "`n")
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $bytes = $sha.ComputeHash((New-Object System.Text.UTF8Encoding($false)).GetBytes($normalized)) } finally { $sha.Dispose() }
    return (-join ($bytes | ForEach-Object { $_.ToString('x2') }))
}

function Read-LandScriptManifest {
    <#
    Читає маніфест <Dir>\parity-verified.json і тексти поруч. Повертає елементи з полем Text у порядку маніфесту
    (бібліотеки першими). Текст із SHA, відмінним від маніфесту, або відсутній файл - виняток з іменем файла.
    #>
    param([Parameter(Mandatory)][string]$Dir)
    $file = Join-Path $Dir 'parity-verified.json'
    if (-not (Test-Path -LiteralPath $file)) { throw "Немає маніфесту паритету $file." }
    $manifest = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
    $entries = @()
    foreach ($m in @($manifest.methodologies)) {
        $path = Join-Path $Dir ([string]$m.file)
        if (-not (Test-Path -LiteralPath $path)) { throw "Немає тексту $path (маніфест $file)." }
        $scriptBody = [IO.File]::ReadAllText($path, [Text.Encoding]::UTF8)
        $sha = Get-LandScriptSha -Text $scriptBody
        if ($sha -ne ([string]$m.sha256).ToLowerInvariant()) {
            throw "Текст $path не збігається з маніфестом паритету (SHA $sha, у маніфесті $($m.sha256)): текст змінено без доказу паритету. Відмова."
        }
        $entries += [pscustomobject]@{
            Code = [string]$m.code; Kind = [string]$m.kind; Version = [string]$m.version; Level = [string]$m.level
            NumericMode = [string]$m.numericMode; CalendarMode = [string]$m.calendarMode; TraceLevel = [string]$m.traceLevel
            Publish = [bool]$m.publish; Text = $scriptBody; Sha = $sha
        }
    }
    return , $entries
}

function New-LandScriptPackage {
    <#
    Пакет ecr-methodology-package версії 2 (POST /api/v1/methodologies/package/import) з елементів маніфесту.
    -Tests: код методології -> масив @{ code; input (об'єкт); expected (об'єкт); tolerance (decimal) } - тести золотого
    набору будуються на стенді (Id документа й записів довідників - локальні), тож у файлах їх немає.
    #>
    param([Parameter(Mandatory)][object[]]$Items, [hashtable]$Tests = @{})
    $list = @()
    foreach ($i in $Items) {
        $cases = @()
        if ($Tests.ContainsKey($i.Code)) {
            foreach ($t in @($Tests[$i.Code])) { $cases += [ordered]@{ code = [string]$t.code; input = $t.input; expected = $t.expected; tolerance = [decimal]$t.tolerance } }
        }
        $list += [ordered]@{
            code = $i.Code; name = [ordered]@{ en = $i.Code }; kind = $i.Kind; group = $null; rowActivityFilter = $null; includedAsLibrary = $false
            content = [ordered]@{
                version = $i.Version; status = $(if ($i.Publish) { 'Published' } else { 'Draft' }); level = $i.Level; numericMode = $i.NumericMode; calendarMode = $i.CalendarMode
                traceLevel = $i.TraceLevel; scriptText = $i.Text; scriptHash = $i.Sha; imports = @(); tests = $cases; notTransferred = $null
            }
        }
    }
    return [ordered]@{ format = 'ecr-methodology-package'; version = 2; exportedAt = $null; productVersion = $null; methodologies = $list }
}
