# tools/access-owner/AccessOwner.Lib.ps1
# P-1130-ACCESS-ON: planning and verification of the owner access mode. No HTTP here except through the -Api script block
# ({ param($Method, $Path, $Body) -> @{ Status; Json; Text } }), so every function is testable without a server.

function New-AccessPassword {
    <# 24 characters, all four classes, from the cryptographic generator. The value is only ever returned to the caller that writes -OutFile. #>
    $sets = 'ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnpqrstuvwxyz', '23456789', '!#%+-_=?'
    $all = -join $sets
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $pick = {
            param([string]$from)
            $limit = 256 - (256 % $from.Length)
            $b = New-Object byte[] 1
            do { $rng.GetBytes($b) } while ($b[0] -ge $limit)
            $from[$b[0] % $from.Length]
        }
        $chars = New-Object System.Collections.Generic.List[char]
        foreach ($set in $sets) { $chars.Add((& $pick $set)) }
        while ($chars.Count -lt 24) { $chars.Add((& $pick $all)) }
        # Fisher-Yates over a byte source: the four guaranteed characters do not stay in front.
        for ($i = $chars.Count - 1; $i -gt 0; $i--) {
            $b = New-Object byte[] 1
            $limit = 256 - (256 % ($i + 1))
            do { $rng.GetBytes($b) } while ($b[0] -ge $limit)
            $j = $b[0] % ($i + 1)
            $t = $chars[$i]; $chars[$i] = $chars[$j]; $chars[$j] = $t
        }
        return -join $chars
    }
    finally { $rng.Dispose() }
}

function Test-InsideGit {
    param([Parameter(Mandatory)][string]$Path)
    $dir = Split-Path -Parent ([IO.Path]::GetFullPath($Path))
    while ($dir) {
        if (Test-Path -LiteralPath (Join-Path $dir '.git')) { return $true }
        $dir = Split-Path -Parent $dir
    }
    return $false
}

function Assert-OutFile {
    <# The password file: absolute, outside any git work tree, its folder exists. #>
    param([string]$OutFile)
    if ([string]::IsNullOrWhiteSpace($OutFile)) { throw '-OutFile is required: created users need a place for their one-time passwords.' }
    if (-not [IO.Path]::IsPathRooted($OutFile)) { throw '-OutFile must be an absolute path.' }
    if (Test-InsideGit $OutFile) { throw '-OutFile is inside a git work tree. Choose a folder outside the repository.' }
    if (-not (Test-Path -LiteralPath (Split-Path -Parent $OutFile) -PathType Container)) { throw "-OutFile folder does not exist: $(Split-Path -Parent $OutFile)" }
}

function Protect-SecretFile {
    <# OPS-8: the password file is created (empty) and its access narrowed BEFORE any password is written; an existing file is
       narrowed the same way. Windows: a protected ACL (no inheritance from the folder) with only the current user, Administrators
       and SYSTEM; elsewhere mode 600. Why: the folder of -OutFile is often a shared or profile-wide one, and the inherited ACL
       let every reader of that folder read the one-time passwords. Throws when the access cannot be narrowed, so no password is
       ever written into a file that others can read. #>
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { [IO.File]::WriteAllText($Path, '') }
    if ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop') {
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl = New-Object Security.AccessControl.FileSecurity
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in @($me, (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')), (New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))) {
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'Allow')))
        }
        # Not Set-Acl: it may try to write the audit part (SACL) too and then fails without SeSecurityPrivilege (seen on
        # Windows PowerShell 5.1). SetAccessControl writes only the changed part (DACL) and throws on failure.
        $info = New-Object IO.FileInfo($Path)
        if ($PSVersionTable.PSEdition -eq 'Desktop') { $info.SetAccessControl($acl) }
        else { [IO.FileSystemAclExtensions]::SetAccessControl($info, $acl) }
        $check = Get-Acl -LiteralPath $Path -ErrorAction Stop
        $allowed = @($me.Value, 'S-1-5-32-544', 'S-1-5-18')
        $foreign = @($check.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | Where-Object { $allowed -notcontains $_.IdentityReference.Value })
        if (-not $check.AreAccessRulesProtected -or $foreign.Count -gt 0) { throw "-OutFile access could not be limited to the current user: $Path" }
    }
    else {
        & chmod 600 -- $Path
        if ($LASTEXITCODE -ne 0) { throw "-OutFile access could not be limited to the current user: $Path" }
    }
}

function Add-IssuedPassword {
    <# The only writer of -OutFile: narrows the access of the file first (Protect-SecretFile), then appends "user<TAB>password". #>
    param([Parameter(Mandatory)][string]$OutFile, [Parameter(Mandatory)][string]$UserName, [Parameter(Mandatory)][string]$Password)
    Protect-SecretFile -Path $OutFile
    Add-Content -LiteralPath $OutFile -Value ("{0}`t{1}" -f $UserName, $Password) -Encoding UTF8
}

function Get-Field {
    param($Row, [string]$Name)
    $p = $Row.PSObject.Properties[$Name]
    if ($null -eq $p -or $null -eq $p.Value) { return '' }
    return ([string]$p.Value).Trim()
}

function Split-List {
    param([string]$Value)
    return @($Value -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

function Read-AccessInput {
    <# Reads and validates the CSV files of -InputDir; a missing file is an empty list. Throws with ALL problems at once. #>
    param([Parameter(Mandatory)][string]$InputDir)
    if (-not (Test-Path -LiteralPath $InputDir -PathType Container)) { throw "-InputDir not found: $InputDir" }
    $read = {
        param($name)
        $f = Join-Path $InputDir $name
        if (Test-Path -LiteralPath $f) { return @(Import-Csv -LiteralPath $f -Encoding UTF8) }
        return @()
    }
    $errors = New-Object System.Collections.Generic.List[string]
    $users = @(& $read 'users.csv' | ForEach-Object {
        [pscustomobject]@{ UserName = Get-Field $_ 'UserName'; DisplayName = Get-Field $_ 'DisplayName'; Email = Get-Field $_ 'Email'; Roles = Split-List (Get-Field $_ 'Roles') }
    })
    $seen = @{}
    foreach ($u in $users) {
        if (-not $u.UserName) { $errors.Add('users.csv: UserName is empty.') ; continue }
        if ($seen.ContainsKey($u.UserName.ToLowerInvariant())) { $errors.Add("users.csv: $($u.UserName) is listed twice.") }
        $seen[$u.UserName.ToLowerInvariant()] = $true
        if (-not $u.DisplayName) { $errors.Add("users.csv: $($u.UserName) has no DisplayName.") }
    }
    $number = {
        param($file, $row, $name, [switch]$Optional)
        $v = Get-Field $row $name
        if (-not $v) { if (-not $Optional) { $errors.Add("${file}: $name is empty.") }; return $null }
        $n = 0L
        if (-not [long]::TryParse($v, [ref]$n) -or $n -le 0) { $errors.Add("${file}: $name '$v' is not a positive whole number."); return $null }
        return $n
    }
    $owners = @(& $read 'owners.csv' | ForEach-Object {
        $o = [pscustomobject]@{ DocumentId = & $number 'owners.csv' $_ 'DocumentId'; OwnerUserName = Get-Field $_ 'OwnerUserName' }
        if (-not $o.OwnerUserName) { $errors.Add("owners.csv: document $($o.DocumentId) has no OwnerUserName.") }
        $o
    })
    $handoffs = @(& $read 'handoffs.csv' | ForEach-Object {
        $h = [pscustomobject]@{
            DocumentId = & $number 'handoffs.csv' $_ 'DocumentId'
            SheetCode = Get-Field $_ 'SheetCode'; TableCode = Get-Field $_ 'TableCode'
            MonthNumber = & $number 'handoffs.csv' $_ 'MonthNumber' -Optional
            PeriodKey = & $number 'handoffs.csv' $_ 'PeriodKey' -Optional
            Performers = Split-List (Get-Field $_ 'Performers')
            Exclusive = (Get-Field $_ 'Exclusive') -notin 'no', 'false', '0'
            Note = Get-Field $_ 'Note'
        }
        if (@($h.Performers).Count -eq 0) { $errors.Add("handoffs.csv: document $($h.DocumentId) has no Performers.") }
        if ($null -ne $h.MonthNumber -and $h.MonthNumber -gt 12) { $errors.Add("handoffs.csv: MonthNumber $($h.MonthNumber) is not 1..12.") }
        $h
    })
    $limits = @(& $read 'limits.csv' | ForEach-Object {
        $l = [pscustomobject]@{ TemplateCode = Get-Field $_ 'TemplateCode'; MaxDocuments = & $number 'limits.csv' $_ 'MaxDocuments' -Optional }
        if (-not $l.TemplateCode) { $errors.Add('limits.csv: TemplateCode is empty.') }
        $l
    })
    if ($errors.Count -gt 0) { throw ("Input problems:`n - " + ($errors -join "`n - ")) }
    return [pscustomobject]@{ Users = $users; Owners = $owners; Handoffs = $handoffs; Limits = $limits }
}

function Invoke-AccessApi {
    param([Parameter(Mandatory)][scriptblock]$Api, [string]$Method, [string]$Path, $Body = $null, [int[]]$Ok = @(200, 201, 204))
    $r = & $Api $Method $Path $Body
    if ($Ok -notcontains [int]$r.Status) {
        # The body of a request is never echoed: it may carry a one-time password.
        $code = ''
        if ($null -ne $r.Json -and $r.Json.PSObject.Properties['messageKey']) { $code = [string]$r.Json.messageKey }
        throw "$Method $Path -> HTTP $($r.Status) $code"
    }
    return $r
}

function Get-AllItems {
    param([scriptblock]$Api, [string]$Path)
    $items = @(); $cursor = $null
    do {
        $sep = '?'; if ($Path.Contains('?')) { $sep = '&' }
        $q = "$Path${sep}limit=200"
        if ($cursor) { $q += '&cursor=' + [Uri]::EscapeDataString($cursor) }
        $j = (Invoke-AccessApi $Api GET $q).Json
        if ($null -ne $j -and $j -isnot [array] -and $j.PSObject.Properties['items']) { $items += @($j.items); $cursor = [string]$j.nextCursor }
        else { $items += @($j); $cursor = $null }
    } while ($cursor)
    return $items
}

function Get-UserMap {
    param([scriptblock]$Api)
    $map = @{}
    foreach ($u in (Get-AllItems $Api '/api/v1/users')) { $map[([string]$u.userName).ToLowerInvariant()] = $u }
    return $map
}

function Invoke-AccessPrepare {
    <# Users, roles, template limits, document owners. -Apply:$false only lists the steps. Returns the steps (no secrets). #>
    param([scriptblock]$Api, $Plan, [bool]$Apply, [string]$OutFile)
    $steps = New-Object System.Collections.Generic.List[object]
    $add = { param($kind, $target, $action) $steps.Add([pscustomobject]@{ Kind = $kind; Target = $target; Action = $action }) }

    $roles = @{}
    foreach ($r in @((Invoke-AccessApi $Api GET '/api/v1/roles').Json)) { $roles[[string]$r.code] = $r }
    foreach ($code in @($Plan.Users | ForEach-Object { $_.Roles } | Sort-Object -Unique)) {
        if (-not $roles.ContainsKey($code)) { throw "Role '$code' does not exist." }
        if (-not $roles[$code].isActive) { throw "Role '$code' is not active." }
        if (@($roles[$code].dangerousPermissions).Count -gt 0) { throw "Role '$code' carries dangerous permissions: assign it by hand in the product." }
    }

    $map = Get-UserMap $Api
    foreach ($u in $Plan.Users) {
        $key = $u.UserName.ToLowerInvariant()
        if (-not $map.ContainsKey($key)) {
            & $add 'user' $u.UserName 'create'
            if ($Apply) {
                $secret = New-AccessPassword
                # Written before the call: a crash in between leaves a useless line, never a user nobody can sign in as.
                Add-IssuedPassword -OutFile $OutFile -UserName $u.UserName -Password $secret
                $body = @{ userName = $u.UserName; provider = 'Local'; sid = $null; displayName = $u.DisplayName; initialPassword = $secret; roleCodes = @($u.Roles) }
                if ($u.Email) { $body.email = $u.Email }
                $null = Invoke-AccessApi $Api POST '/api/v1/users' $body
            }
            continue
        }
        $known = $map[$key]
        if (-not $known.isActive) { throw "User '$($u.UserName)' exists but is not active: decide by hand." }
        $current = @((Invoke-AccessApi $Api GET "/api/v1/users/$($known.id)/role-assignments").Json)
        $have = @($current | ForEach-Object { [string]$_.roleCode })
        $missing = @($u.Roles | Where-Object { $have -notcontains $_ })
        if ($missing.Count -eq 0) { & $add 'roles' $u.UserName 'already'; continue }
        # PUT replaces the whole set: an assignment with a scope or a validity window is not rebuilt by a tool.
        if (@($current | Where-Object { $_.scope -or $_.validFrom -or $_.validTo }).Count -gt 0) {
            throw "User '$($u.UserName)' has scoped or dated role assignments: add $($missing -join ', ') by hand in the product."
        }
        & $add 'roles' $u.UserName ('add ' + ($missing -join ', '))
        if ($Apply) { $null = Invoke-AccessApi $Api PUT "/api/v1/users/$($known.id)/roles" @{ roleCodes = @($have + $missing) } }
    }

    if (@($Plan.Limits).Count -gt 0) {
        $templates = Get-AllItems $Api '/api/v1/templates'
        foreach ($l in $Plan.Limits) {
            $tpl = @($templates | Where-Object { [string]$_.code -ceq $l.TemplateCode })
            if ($tpl.Count -ne 1) { throw "Template '$($l.TemplateCode)' not found." }
            $card = (Invoke-AccessApi $Api GET "/api/v1/templates/$($tpl[0].id)").Json
            $now = $card.maxDocumentsPerProject
            if ([string]$now -eq [string]$l.MaxDocuments) { & $add 'limit' $l.TemplateCode 'already'; continue }
            & $add 'limit' $l.TemplateCode ("{0} -> {1}" -f $(if ($null -eq $now) { 'none' } else { $now }), $(if ($null -eq $l.MaxDocuments) { 'none' } else { $l.MaxDocuments }))
            if ($Apply) { $null = Invoke-AccessApi $Api PUT "/api/v1/templates/$($tpl[0].id)/document-policy" @{ maxDocumentsPerProject = $l.MaxDocuments } }
        }
    }

    if ($Apply) { $map = Get-UserMap $Api }
    foreach ($o in $Plan.Owners) {
        $doc = (Invoke-AccessApi $Api GET "/api/v1/documents/$($o.DocumentId)").Json
        $key = $o.OwnerUserName.ToLowerInvariant()
        if (-not $map.ContainsKey($key)) {
            if (-not $Apply -and @($Plan.Users | Where-Object { $_.UserName -ieq $o.OwnerUserName }).Count -eq 1) { & $add 'owner' $o.DocumentId "-> $($o.OwnerUserName) (new user)"; continue }
            throw "owners.csv: user '$($o.OwnerUserName)' does not exist."
        }
        if ([string]$doc.ownerUserId -eq [string]$map[$key].id) { & $add 'owner' $o.DocumentId 'already'; continue }
        & $add 'owner' $o.DocumentId "$($doc.ownerDisplayName) -> $($o.OwnerUserName)"
        if ($Apply) { $null = Invoke-AccessApi $Api POST "/api/v1/documents/$($o.DocumentId)/owner" @{ newOwnerUserId = [int]$map[$key].id } }
    }
    return $steps
}

function Get-ProjectByCode {
    param([scriptblock]$Api, [string]$Code)
    $p = @(Get-AllItems $Api '/api/v1/projects' | Where-Object { [string]$_.code -ceq $Code })
    if ($p.Count -ne 1) { throw "Project '$Code' not found (or not visible to the signed-in user)." }
    return $p[0]
}

function Invoke-AccessMode {
    <# Switches the project to owner mode; 409 accessModeBusy is returned as steps 'blocked' (nothing changed). #>
    param([scriptblock]$Api, [string]$ProjectCode, [bool]$Apply, [ValidateSet('OwnerScoped', 'Legacy')][string]$Mode = 'OwnerScoped')
    $project = Get-ProjectByCode $Api $ProjectCode
    if ([string]$project.documentAccessMode -eq $Mode) { return [pscustomobject]@{ Kind = 'mode'; Target = $ProjectCode; Action = 'already' } }
    if (-not $Apply) { return [pscustomobject]@{ Kind = 'mode'; Target = $ProjectCode; Action = "$($project.documentAccessMode) -> $Mode" } }
    $r = & $Api PUT "/api/v1/projects/$($project.id)/document-access-mode" @{ mode = $Mode }
    if ([int]$r.Status -eq 200) { return [pscustomobject]@{ Kind = 'mode'; Target = $ProjectCode; Action = "$($project.documentAccessMode) -> $Mode" } }
    if ([int]$r.Status -eq 409 -and [string]$r.Json.errorCode -eq 'ECR-PRJ-4091') {
        return @($r.Json.items | ForEach-Object { [pscustomobject]@{ Kind = 'blocked'; Target = "document $($_.documentId) $($_.documentKey)"; Action = ("{0} {1} {2} {3}" -f $_.kind, $_.sheetCode, $_.tableCode, $_.periodKey).Trim() } }) +
            [pscustomobject]@{ Kind = 'blocked'; Target = $ProjectCode; Action = "submitted $($r.Json.submittedCount), sent to owner $($r.Json.filledCount), not from the owner $($r.Json.foreignCount)" }
    }
    throw "PUT document-access-mode -> HTTP $($r.Status) $([string]$r.Json.messageKey)"
}

function Test-SameSlice {
    param($Slice, $Handoff)
    $norm = { param($v) if ($null -eq $v -or [string]$v -eq '') { '' } else { [string]$v } }
    return ((& $norm $Slice.sheetCode) -ceq (& $norm $Handoff.SheetCode)) -and ((& $norm $Slice.tableCode) -ceq (& $norm $Handoff.TableCode)) -and
        ((& $norm $Slice.monthNumber) -eq (& $norm $Handoff.MonthNumber)) -and ((& $norm $Slice.periodKey) -eq (& $norm $Handoff.PeriodKey))
}

function Invoke-AccessHandoffs {
    <# Assignments of the documents where the server lets the signed-in user issue them (owner or administrator); the rest is 'skipped'. #>
    param([scriptblock]$Api, $Plan, [bool]$Apply)
    $steps = New-Object System.Collections.Generic.List[object]
    $add = { param($target, $action) $steps.Add([pscustomobject]@{ Kind = 'handoff'; Target = $target; Action = $action }) }
    foreach ($group in ($Plan.Handoffs | Group-Object DocumentId)) {
        $id = [long]$group.Name
        $card = & $Api GET "/api/v1/documents/$id" $null
        if ([int]$card.Status -ne 200) { foreach ($h in $group.Group) { & $add "document $id" 'skipped: document is not visible' }; continue }
        # The server decides (the owner, or the administrator - AC-44); the tool does not guess from names.
        if (-not $card.Json.canManageEditAccess) {
            foreach ($h in $group.Group) { & $add "document $id" 'skipped: the signed-in user may not issue assignments here' }
            continue
        }
        $existing = @((Invoke-AccessApi $Api GET "/api/v1/documents/$id/edit-assignments").Json.assignments)
        foreach ($h in $group.Group) {
            $label = ("document {0} {1} {2} {3}{4}" -f $id, $h.SheetCode, $h.TableCode, $h.MonthNumber, $h.PeriodKey) -replace '\s+', ' '
            $recipients = New-Object System.Collections.Generic.List[int]
            $pending = $false
            foreach ($name in $h.Performers) {
                $found = @((Invoke-AccessApi $Api GET ("/api/v1/documents/$id/edit-assignments/candidates?q=" + [Uri]::EscapeDataString($name))).Json.items | Where-Object { [string]$_.displayName -ieq $name })
                if ($found.Count -eq 0 -and -not $Apply -and @($Plan.Users | Where-Object { $_.DisplayName -ieq $name }).Count -eq 1) { $pending = $true; continue }
                if ($found.Count -ne 1) { throw "${label}: performer '$name' matches $($found.Count) people by display name." }
                $recipients.Add([int]$found[0].userId)
            }
            if ($pending) { & $add $label 'create (performer is a new user)'; continue }
            $same = @($existing | Where-Object { (Test-SameSlice $_.slice $h) -and ([string]$_.level -eq 'Write') })
            if ($same.Count -eq 1) {
                $have = @($same[0].recipients | ForEach-Object { [int]$_.userId })
                if (@($recipients | Where-Object { $have -notcontains $_ }).Count -eq 0) { & $add $label 'already'; continue }
                & $add $label 'add performers'
                if ($Apply) {
                    $null = Invoke-AccessApi $Api POST "/api/v1/documents/$id/edit-assignments" (New-HandoffBody $h (@($have + $recipients) | Sort-Object -Unique) ([string]$same[0].version))
                }
                continue
            }
            & $add $label 'create'
            if ($Apply) { $null = Invoke-AccessApi $Api POST "/api/v1/documents/$id/edit-assignments" (New-HandoffBody $h $recipients $null) }
        }
    }
    return $steps
}

function Get-IssuedPasswords {
    <# Passwords of one user from -OutFile, the newest first (at most two: a crash between "written" and "changed" leaves one extra line). #>
    param([string]$OutFile, [string]$UserName)
    if (-not (Test-Path -LiteralPath $OutFile)) { return @() }
    $mine = @(Get-Content -LiteralPath $OutFile -Encoding UTF8 | Where-Object { $_.Contains("`t") -and ($_ -split "`t", 2)[0] -ieq $UserName } | ForEach-Object { ($_ -split "`t", 2)[1] })
    [array]::Reverse($mine)
    return @($mine | Select-Object -First 2)
}

function Connect-IssuedUser {
    <# Signs in as a user created by Prepare. Returns '' (signed in), 'noPassword', 'refused' or 'mustChange' (preview only).
       The first sign-in changes the one-time password through the product; the new one goes to -OutFile before the call. #>
    param([scriptblock]$Api, [scriptblock]$SignIn, [string]$UserName, [string]$OutFile, [bool]$Apply)
    $known = @(Get-IssuedPasswords $OutFile $UserName)
    if ($known.Count -eq 0) { return 'noPassword' }
    $current = $null
    foreach ($p in $known) { if (& $SignIn $UserName $p) { $current = $p; break } }
    if ($null -eq $current) { return 'refused' }
    if (-not [bool](Invoke-AccessApi $Api GET '/api/v1/me').Json.mustChangePassword) { return '' }
    if (-not $Apply) { return 'mustChange' }
    $next = New-AccessPassword
    Add-IssuedPassword -OutFile $OutFile -UserName $UserName -Password $next
    $null = Invoke-AccessApi $Api POST '/api/v1/auth/change-password' @{ currentPassword = $current; newPassword = $next }
    # The product ends the session with the password: a new sign-in is the proof that the new password works.
    if (-not (& $SignIn $UserName $next)) { return 'refused' }
    return ''
}

function Invoke-AccessOwnerHandoffs {
    <# Assignments of every owner of owners.csv, signed in as that owner (passwords issued by Prepare). #>
    param([scriptblock]$Api, [scriptblock]$SignIn, $Plan, [bool]$Apply, [string]$OutFile)
    $steps = New-Object System.Collections.Generic.List[object]
    $add = { param($target, $action) $steps.Add([pscustomobject]@{ Kind = 'handoff'; Target = $target; Action = $action }) }
    $ownerOf = @{}
    foreach ($o in $Plan.Owners) { $ownerOf[[string]$o.DocumentId] = $o.OwnerUserName }
    foreach ($h in @($Plan.Handoffs | Where-Object { -not $ownerOf.ContainsKey([string]$_.DocumentId) })) {
        & $add "document $($h.DocumentId)" 'skipped: the document is not in owners.csv'
    }
    foreach ($owner in @($ownerOf.Values | Sort-Object -Unique)) {
        $own = @($Plan.Handoffs | Where-Object { $ownerOf.ContainsKey([string]$_.DocumentId) -and $ownerOf[[string]$_.DocumentId] -ieq $owner })
        if ($own.Count -eq 0) { continue }
        $why = Connect-IssuedUser -Api $Api -SignIn $SignIn -UserName $owner -OutFile $OutFile -Apply $Apply
        if ($why -eq 'noPassword') { & $add $owner 'skipped: no issued password, this owner issues the assignments in person'; continue }
        if ($why -eq 'refused') { $steps.Add([pscustomobject]@{ Kind = 'blocked'; Target = $owner; Action = 'sign-in refused (password changed by the person?)' }); continue }
        if ($why -eq 'mustChange') { & $add $owner "first sign-in: the password will be changed, then $($own.Count) assignment(s)"; continue }
        $part = [pscustomobject]@{ Users = $Plan.Users; Owners = $Plan.Owners; Limits = $Plan.Limits; Handoffs = $own }
        foreach ($s in @(Invoke-AccessHandoffs -Api $Api -Plan $part -Apply $Apply)) { $steps.Add($s) }
    }
    return $steps
}

function New-HandoffBody {
    param($Handoff, $Recipients, [string]$BaseVersion)
    $blank = { param($v) if ($null -eq $v -or [string]$v -eq '') { $null } else { $v } }
    $body = @{
        slice = @{ sheetCode = & $blank $Handoff.SheetCode; tableCode = & $blank $Handoff.TableCode; monthNumber = $Handoff.MonthNumber; periodKey = $Handoff.PeriodKey }
        recipientUserIds = @($Recipients | ForEach-Object { [int]$_ })
        isExclusive = [bool]$Handoff.Exclusive
        level = 'Write'
    }
    if ($Handoff.Note) { $body.note = $Handoff.Note }
    if ($BaseVersion) { $body.baseVersion = $BaseVersion }
    return $body
}

function Get-AccessMatrix {
    <# Read-only: listed user x listed document -> Owner | SeesAll | Performer (n) | None, with the expected value next to it. #>
    param([scriptblock]$Api, $Plan, [string]$ProjectCode)
    $project = Get-ProjectByCode $Api $ProjectCode
    $map = Get-UserMap $Api
    $rows = New-Object System.Collections.Generic.List[object]
    $docs = @(@($Plan.Owners | ForEach-Object { $_.DocumentId }) + @($Plan.Handoffs | ForEach-Object { $_.DocumentId }) | Sort-Object -Unique)
    $info = @{}
    foreach ($d in $docs) {
        $card = (Invoke-AccessApi $Api GET "/api/v1/documents/$d").Json
        $list = & $Api GET "/api/v1/documents/$d/edit-assignments" $null
        $assignments = @(); if ([int]$list.Status -eq 200) { $assignments = @($list.Json.assignments) }
        $info[[string]$d] = @{ Card = $card; Assignments = $assignments }
    }
    foreach ($u in $Plan.Users) {
        $known = $map[$u.UserName.ToLowerInvariant()]
        if ($null -eq $known) { $rows.Add([pscustomobject]@{ User = $u.UserName; Document = '-'; Actual = 'no such user'; Expected = 'user'; Ok = $false }); continue }
        $access = (Invoke-AccessApi $Api GET "/api/v1/security/users/$($known.id)/effective-access?resource=Project:$($project.id)").Json
        foreach ($d in $docs) {
            $i = $info[[string]$d]
            $slices = @($i.Assignments | Where-Object { @($_.recipients | Where-Object { [string]$_.userId -eq [string]$known.id }).Count -gt 0 }).Count
            $actual = 'None'
            if ([string]$i.Card.ownerUserId -eq [string]$known.id) { $actual = 'Owner' }
            elseif ($access.seesAllDocuments -eq $true) { $actual = 'SeesAll' }
            elseif ($slices -gt 0) { $actual = "Performer ($slices)" }
            $planned = @($Plan.Handoffs | Where-Object { $_.DocumentId -eq $d -and @($_.Performers | Where-Object { $_ -ieq $u.DisplayName }).Count -gt 0 }).Count
            $expected = 'None'
            if (@($Plan.Owners | Where-Object { $_.DocumentId -eq $d -and $_.OwnerUserName -ieq $u.UserName }).Count -gt 0) { $expected = 'Owner' }
            elseif ($planned -gt 0) { $expected = "Performer ($planned)" }
            # SeesAll is a property of the person's roles, not of these files: it satisfies 'None' and 'Performer' as a wider right and is shown as is.
            $ok = ($actual -eq $expected) -or ($actual -eq 'SeesAll' -and $expected -ne 'Owner')
            $rows.Add([pscustomobject]@{ User = $u.UserName; Document = $d; Actual = $actual; Expected = $expected; Ok = $ok })
        }
    }
    $mode = [string]$project.documentAccessMode
    $rows.Add([pscustomobject]@{ User = '*'; Document = $ProjectCode; Actual = $mode; Expected = 'OwnerScoped'; Ok = ($mode -eq 'OwnerScoped') })
    return $rows
}
