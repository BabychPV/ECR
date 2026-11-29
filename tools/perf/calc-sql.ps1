# Helper for tools\perf scripts: run a query on a COPY database and return rows as objects.
# Dot-source it: . C:\...\tools\perf\calc-sql.ps1 ; Invoke-CopyQuery -Database EcrLandB22Reh -Query '...'
# ⛔ Copies only: the database name must match EcrLand*Reh* (never ECR / EcrLandUi / FLERT / EcrLegacyProd).

function Assert-CopyDatabase([string]$Database) {
    if ($Database -notmatch '^EcrLand\w*Reh\w*$') { throw "refused database '$Database' (copies EcrLand*Reh* only)" }
}

function Invoke-CopyQuery {
    param([Parameter(Mandatory)][string]$Database, [Parameter(Mandatory)][string]$Query, [int]$Timeout = 600)
    Assert-CopyDatabase $Database
    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=localhost;Database=$Database;Integrated Security=true;TrustServerCertificate=True;Application Name=calc-parity"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandTimeout = $Timeout
        $cmd.CommandText = $Query
        $reader = $cmd.ExecuteReader()
        $rows = New-Object System.Collections.Generic.List[object]
        do {
            while ($reader.Read()) {
                $values = New-Object object[] $reader.FieldCount
                [void]$reader.GetValues($values)
                $rows.Add([object]$values)
            }
        } while ($reader.NextResult())
        $reader.Close()
        return ,$rows
    } finally { $cn.Close() }
}

function Format-CopyValue($v) {
    if ($v -is [DBNull] -or $null -eq $v) { return '<null>' }
    if ($v -is [decimal]) { return $v.ToString([Globalization.CultureInfo]::InvariantCulture) }
    if ($v -is [double] -or $v -is [single]) { return $v.ToString('R', [Globalization.CultureInfo]::InvariantCulture) }
    if ($v -is [datetime]) { return $v.ToString('o') }
    if ($v -is [byte[]]) { return [Convert]::ToBase64String($v) }
    return [string]$v
}
