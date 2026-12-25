# tools/tests/AccessOwner-Lib.Tests.ps1
# P-1130-ACCESS-ON: the owner access tool - preview writes nothing, apply is idempotent, passwords never leave -OutFile.
Describe 'AccessOwner library' {
    BeforeAll {
        $root = (Resolve-Path (Join-Path (Join-Path $PSScriptRoot '..') '..')).Path
        . (Join-Path $root 'tools/access-owner/AccessOwner.Lib.ps1')

        function Get-Rejection([scriptblock]$Block) { try { & $Block | Out-Null; return $null } catch { return $_.Exception.Message } }
        function New-TempDir {
            $d = Join-Path ([IO.Path]::GetTempPath()) ('acc-' + [Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $d | Out-Null
            return $d
        }

        # A small in-memory server: users, roles, one template, one document, one project.
        function New-World {
            $w = @{
                Calls = New-Object System.Collections.Generic.List[string]
                Users = New-Object System.Collections.Generic.List[object]
                Assign = @{}
                Max = $null; Owner = 1; Mode = 'Legacy'; Busy = $false; Me = 1
                Assignments = New-Object System.Collections.Generic.List[object]
                Passwords = New-Object System.Collections.Generic.List[string]
            }
            $w.Users.Add([pscustomobject]@{ id = 1; userName = 'admin'; displayName = 'Admin'; isActive = $true })
            $w.Assign['1'] = @()
            return $w
        }
        function New-Api($w) {
            return {
                param($Method, $Path, $Body)
                $w.Calls.Add("$Method $Path")
                $ok = { param($j) [pscustomobject]@{ Status = 200; Json = $j; Text = '' } }
                if ($Method -eq 'GET' -and $Path -match '^/api/v1/users\?') { return & $ok ([pscustomobject]@{ items = $w.Users.ToArray(); nextCursor = $null }) }
                if ($Method -eq 'GET' -and $Path -eq '/api/v1/roles') {
                    return & $ok @(
                        [pscustomobject]@{ code = 'LandDataEntry'; isActive = $true; dangerousPermissions = @() },
                        [pscustomobject]@{ code = 'Danger'; isActive = $true; dangerousPermissions = @('x') })
                }
                if ($Method -eq 'POST' -and $Path -eq '/api/v1/users') {
                    $id = $w.Users.Count + 1
                    $w.Passwords.Add([string]$Body.initialPassword)
                    $w.Users.Add([pscustomobject]@{ id = $id; userName = $Body.userName; displayName = $Body.displayName; isActive = $true })
                    $w.Assign["$id"] = @($Body.roleCodes | ForEach-Object { [pscustomobject]@{ roleCode = $_; scope = $null; validFrom = $null; validTo = $null } })
                    return [pscustomobject]@{ Status = 201; Json = [pscustomobject]@{ userId = $id }; Text = '' }
                }
                if ($Path -match '^/api/v1/users/(\d+)/role-assignments$') { return & $ok @($w.Assign[$Matches[1]]) }
                if ($Method -eq 'PUT' -and $Path -match '^/api/v1/users/(\d+)/roles$') {
                    $w.Assign[$Matches[1]] = @($Body.roleCodes | ForEach-Object { [pscustomobject]@{ roleCode = $_; scope = $null; validFrom = $null; validTo = $null } })
                    return & $ok $null
                }
                if ($Path -match '^/api/v1/templates\?') { return & $ok ([pscustomobject]@{ items = @([pscustomobject]@{ id = 5; code = 'HSE401' }); nextCursor = $null }) }
                if ($Method -eq 'GET' -and $Path -eq '/api/v1/templates/5') { return & $ok ([pscustomobject]@{ maxDocumentsPerProject = $w.Max }) }
                if ($Path -eq '/api/v1/templates/5/document-policy') { $w.Max = $Body.maxDocumentsPerProject; return & $ok $null }
                if ($Method -eq 'GET' -and $Path -eq '/api/v1/documents/96') {
                    return & $ok ([pscustomobject]@{ ownerUserId = $w.Owner; ownerDisplayName = 'x'; canManageEditAccess = ($w.Owner -eq $w.Me) })
                }
                if ($Path -eq '/api/v1/documents/96/owner') { $w.Owner = $Body.newOwnerUserId; return & $ok $null }
                if ($Path -eq '/api/v1/me') { return & $ok ([pscustomobject]@{ userId = $w.Me }) }
                if ($Path -match 'candidates') {
                    return & $ok ([pscustomobject]@{ items = @($w.Users | ForEach-Object { [pscustomobject]@{ userId = $_.id; displayName = $_.displayName } }); part = $null })
                }
                if ($Path -eq '/api/v1/documents/96/edit-assignments' -and $Method -eq 'GET') { return & $ok ([pscustomobject]@{ assignments = $w.Assignments.ToArray() }) }
                if ($Path -eq '/api/v1/documents/96/edit-assignments') {
                    $w.Assignments.Add([pscustomobject]@{ slice = [pscustomobject]$Body.slice; level = 'Write'; version = 'v1'; recipients = @($Body.recipientUserIds | ForEach-Object { [pscustomobject]@{ userId = $_ } }) })
                    return & $ok $null
                }
                if ($Path -match '^/api/v1/projects\?') { return & $ok ([pscustomobject]@{ items = @([pscustomobject]@{ id = 9; code = 'P'; documentAccessMode = $w.Mode }); nextCursor = $null }) }
                if ($Path -eq '/api/v1/projects/9/document-access-mode') {
                    if ($w.Busy) {
                        return [pscustomobject]@{ Status = 409; Text = ''; Json = [pscustomobject]@{
                            errorCode = 'ECR-PRJ-4091'; messageKey = 'k'; submittedCount = '1'; filledCount = '0'; foreignCount = '0'
                            items = @([pscustomobject]@{ kind = 'SubmittedSheet'; documentId = 96; documentKey = 'D96'; sheetCode = 'S1'; tableCode = $null; periodKey = 202601 }) } }
                    }
                    $w.Mode = $Body.mode
                    return & $ok $null
                }
                if ($Path -like '/api/v1/security/users/*/effective-access*') { return & $ok ([pscustomobject]@{ seesAllDocuments = $false }) }
                return [pscustomobject]@{ Status = 404; Json = [pscustomobject]@{ messageKey = 'missing' }; Text = '' }
            }.GetNewClosure()
        }
        function New-Plan {
            $d = New-TempDir
            Set-Content (Join-Path $d 'users.csv') "UserName,DisplayName,Email,Roles`nowner1,Owner One,,LandDataEntry`nperf1,Performer One,," -Encoding UTF8
            Set-Content (Join-Path $d 'limits.csv') "TemplateCode,MaxDocuments`nHSE401,3" -Encoding UTF8
            Set-Content (Join-Path $d 'owners.csv') "DocumentId,OwnerUserName`n96,owner1" -Encoding UTF8
            Set-Content (Join-Path $d 'handoffs.csv') "DocumentId,SheetCode,TableCode,MonthNumber,PeriodKey,Performers,Exclusive,Note`n96,S1,T1,3,,Performer One,yes," -Encoding UTF8
            return Read-AccessInput -InputDir $d
        }
        function Get-Writes($w) { return @($w.Calls | Where-Object { $_ -notlike 'GET *' }) }
    }

    It 'preview reads only' {
        $w = New-World; $api = New-Api $w; $plan = New-Plan
        $steps = @(Invoke-AccessPrepare -Api $api -Plan $plan -Apply $false -OutFile $null)
        $null = Invoke-AccessMode -Api $api -ProjectCode 'P' -Apply $false
        $null = Invoke-AccessHandoffs -Api $api -Plan $plan -Apply $false
        if (@(Get-Writes $w).Count -ne 0) { throw "preview wrote: $(Get-Writes $w)" }
        if (@($steps | Where-Object { $_.Action -eq 'create' }).Count -ne 2) { throw 'preview does not list the new users' }
    }

    It 'apply creates users, limit, owner; the second run changes nothing' {
        $w = New-World; $api = New-Api $w; $plan = New-Plan
        $out = Join-Path (New-TempDir) 'pw.tsv'
        $steps = @(Invoke-AccessPrepare -Api $api -Plan $plan -Apply $true -OutFile $out)
        if ($w.Users.Count -ne 3 -or $w.Max -ne 3 -or $w.Owner -ne 2) { throw "state: $($w.Users.Count) $($w.Max) $($w.Owner)" }
        $lines = @(Get-Content $out)
        if ($lines.Count -ne 2) { throw 'password file' }
        foreach ($p in $w.Passwords) {
            if ($p.Length -lt 20) { throw 'short password' }
            if (@($lines | Where-Object { $_.Contains($p) }).Count -ne 1) { throw 'password is not in the file' }
            if (($steps | Out-String).Contains($p)) { throw 'password is in the output' }
        }
        if (@($w.Passwords | Sort-Object -Unique).Count -ne 2) { throw 'passwords repeat' }

        $w.Calls.Clear()
        $again = @(Invoke-AccessPrepare -Api $api -Plan $plan -Apply $true -OutFile $out)
        if (@(Get-Writes $w).Count -ne 0) { throw "second run wrote: $(Get-Writes $w)" }
        if (@($again | Where-Object { $_.Action -ne 'already' }).Count -ne 0) { throw 'second run is not "already"' }
        if (@(Get-Content $out).Count -ne 2) { throw 'second run issued passwords' }
    }

    It 'OPS-8: the password file is readable only by the current user, Administrators and SYSTEM (or mode 600)' {
        $w = New-World; $api = New-Api $w; $plan = New-Plan
        $out = Join-Path (New-TempDir) 'pw.tsv'
        # A file that already exists with a broad ACL (or mode) is tightened before the first password goes in.
        Set-Content -LiteralPath $out -Value '' -Encoding UTF8
        if ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop') {
            $wide = Get-Acl -LiteralPath $out
            $wide.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier('S-1-1-0')), 'Read', 'Allow')))
            Set-Acl -LiteralPath $out -AclObject $wide
        }
        else { & chmod 644 $out }
        $null = Invoke-AccessPrepare -Api $api -Plan $plan -Apply $true -OutFile $out
        if (@(Get-Content $out | Where-Object { $_ }).Count -ne 2) { throw 'password file' }
        if ($IsWindows -or $PSVersionTable.PSEdition -eq 'Desktop') {
            $acl = Get-Acl -LiteralPath $out
            if (-not $acl.AreAccessRulesProtected) { throw 'the file still inherits the folder ACL' }
            $allowed = @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-32-544', 'S-1-5-18')
            $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
            $foreign = @($rules | Where-Object { $allowed -notcontains $_.IdentityReference.Value -or $_.IsInherited })
            if ($foreign.Count -ne 0) { throw "foreign access: $(($foreign | ForEach-Object { $_.IdentityReference.Value }) -join ', ')" }
            if (@($rules | Where-Object { $_.IdentityReference.Value -eq $allowed[0] }).Count -eq 0) { throw 'the current user lost access' }
        }
        elseif ((& stat -c '%a' $out) -ne '600') { throw "mode $(& stat -c '%a' $out)" }
    }

    It 'handoffs only as the document owner, idempotent' {
        $w = New-World; $api = New-Api $w; $plan = New-Plan
        $null = Invoke-AccessPrepare -Api $api -Plan $plan -Apply $true -OutFile (Join-Path (New-TempDir) 'pw.tsv')
        $w.Calls.Clear()
        $asAdmin = @(Invoke-AccessHandoffs -Api $api -Plan $plan -Apply $true)
        if ($asAdmin[0].Action -notlike 'skipped*' -or @(Get-Writes $w).Count -ne 0) { throw 'a non-owner issued an assignment' }
        $w.Me = 2
        if ((@(Invoke-AccessHandoffs -Api $api -Plan $plan -Apply $true))[0].Action -ne 'create') { throw 'not created' }
        if ((@(Invoke-AccessHandoffs -Api $api -Plan $plan -Apply $true))[0].Action -ne 'already') { throw 'not idempotent' }
        if ($w.Assignments.Count -ne 1) { throw 'duplicate assignment' }
        $rows = @(Get-AccessMatrix -Api $api -Plan $plan -ProjectCode 'P')
        $perf = $rows | Where-Object { $_.User -eq 'perf1' }
        if ($perf.Actual -ne 'Performer (1)' -or -not $perf.Ok) { throw "matrix: $($perf.Actual)" }
        if (($rows | Where-Object { $_.User -eq '*' }).Ok) { throw 'Legacy mode reported as Ok' }
    }

    It 'handoffs signed in as each owner: first password changed once, only in the file, preview changes nothing' {
        $w = New-World; $inner = New-Api $w; $plan = New-Plan
        $out = Join-Path (New-TempDir) 'pw.tsv'
        $null = Invoke-AccessPrepare -Api $inner -Plan $plan -Apply $true -OutFile $out
        $auth = @{ Secrets = @{ owner1 = $w.Passwords[0] }; Must = $true; Changes = 0; Refuse = $false }
        $api = {
            param($Method, $Path, $Body)
            if ($Path -eq '/api/v1/me') { return [pscustomobject]@{ Status = 200; Text = ''; Json = [pscustomobject]@{ userId = $w.Me; mustChangePassword = $auth.Must } } }
            if ($Path -eq '/api/v1/auth/change-password') {
                $w.Calls.Add("$Method $Path")
                if ($Body.currentPassword -cne $auth.Secrets.owner1) { return [pscustomobject]@{ Status = 422; Text = ''; Json = $null } }
                $auth.Secrets.owner1 = $Body.newPassword; $auth.Must = $false; $auth.Changes++
                return [pscustomobject]@{ Status = 204; Text = ''; Json = $null }
            }
            return & $inner $Method $Path $Body
        }.GetNewClosure()
        $signIn = {
            param($UserName, $Secret)
            if ($auth.Refuse -or $UserName -ne 'owner1' -or $Secret -cne $auth.Secrets.owner1) { return $false }
            $w.Me = 2
            return $true
        }.GetNewClosure()

        $w.Calls.Clear()
        $seen = @(Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply $false -OutFile $out)
        if ($seen[0].Action -notlike 'first sign-in*' -or @(Get-Writes $w).Count -ne 0 -or @(Get-Content $out).Count -ne 2) { throw 'preview changed something' }

        $steps = @(Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply $true -OutFile $out)
        if ($steps[0].Action -ne 'create' -or $w.Assignments.Count -ne 1) { throw "not created: $($steps[0].Action)" }
        if ($auth.Changes -ne 1 -or $auth.Secrets.owner1 -ceq $w.Passwords[0]) { throw 'one-time password kept' }
        $last = @(Get-Content $out)[-1]
        if ($last -cne "owner1`t$($auth.Secrets.owner1)") { throw 'new password is not in the file' }
        if (($steps | Out-String).Contains($auth.Secrets.owner1)) { throw 'password is in the output' }

        $again = @(Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply $true -OutFile $out)
        if ($again[0].Action -ne 'already' -or $auth.Changes -ne 1 -or @(Get-Content $out).Count -ne 3) { throw 'not idempotent' }

        # A crash after the line was written and before the change: the older line still signs in.
        Add-Content -LiteralPath $out -Value "owner1`tnever-set" -Encoding UTF8
        if (@(Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply $true -OutFile $out)[0].Action -ne 'already') { throw 'older line not tried' }

        $auth.Refuse = $true
        if (@(Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply $true -OutFile $out)[0].Kind -ne 'blocked') { throw 'refused sign-in not reported' }
        Remove-Item -LiteralPath $out
        if (@(Invoke-AccessOwnerHandoffs -Api $api -SignIn $signIn -Plan $plan -Apply $true -OutFile $out)[0].Action -notlike 'skipped: no issued password*') { throw 'owner without password' }
    }

    It 'the script confirms the stand address, not the project code (the shared client refuses anything else)' {
        $script = Get-Content -Raw -LiteralPath (Join-Path $root 'tools/access-owner/Enable-OwnerAccess.ps1')
        if ($script -notmatch 'Set-EcrStandConfirmation -Stand \$BaseUrl -Url \$BaseUrl') { throw 'every -Apply would be refused' }
    }

    It 'busy mode is reported with causes and not switched; then switched once' {
        $w = New-World; $api = New-Api $w
        $w.Busy = $true
        $r = @(Invoke-AccessMode -Api $api -ProjectCode 'P' -Apply $true)
        if (@($r | Where-Object { $_.Kind -eq 'blocked' }).Count -ne 2 -or $w.Mode -ne 'Legacy') { throw 'busy' }
        $w.Busy = $false
        $null = Invoke-AccessMode -Api $api -ProjectCode 'P' -Apply $true
        if ($w.Mode -ne 'OwnerScoped') { throw 'not switched' }
        if ((Invoke-AccessMode -Api $api -ProjectCode 'P' -Apply $true).Action -ne 'already') { throw 'not idempotent' }
    }

    It 'refuses: scoped assignments, dangerous role, password file inside git, bad CSV' {
        $w = New-World; $api = New-Api $w; $plan = New-Plan
        $w.Users.Add([pscustomobject]@{ id = 2; userName = 'owner1'; displayName = 'Owner One'; isActive = $true })
        $w.Assign['2'] = @([pscustomobject]@{ roleCode = 'Other'; scope = [pscustomobject]@{ projectIds = @(1) }; validFrom = $null; validTo = $null })
        if ((Get-Rejection { Invoke-AccessPrepare -Api $api -Plan $plan -Apply $true -OutFile (Join-Path (New-TempDir) 'p') }) -notlike '*scoped*') { throw 'scoped accepted' }
        if (@(Get-Writes $w).Count -ne 0) { throw 'wrote before refusing' }

        $plan.Users[0].Roles = @('Danger')
        if ((Get-Rejection { Invoke-AccessPrepare -Api $api -Plan $plan -Apply $true -OutFile 'x' }) -notlike '*dangerous*') { throw 'dangerous accepted' }
        if ((Get-Rejection { Assert-OutFile (Join-Path $root 'pw.tsv') }) -notlike '*git*') { throw 'git accepted' }
        if ((Get-Rejection { Assert-OutFile 'pw.tsv' }) -notlike '*absolute*') { throw 'relative accepted' }

        $d = New-TempDir
        Set-Content (Join-Path $d 'owners.csv') "DocumentId,OwnerUserName`nabc,`n" -Encoding UTF8
        $m = Get-Rejection { Read-AccessInput -InputDir $d }
        if ($m -notlike '*not a positive whole number*' -or $m -notlike '*no OwnerUserName*') { throw "csv: $m" }
    }

    It 'handoffs.csv: a month past 12 and a handoff without performers are both rejected, 12 is accepted' {
        $d = New-TempDir
        Set-Content (Join-Path $d 'handoffs.csv') "DocumentId,SheetCode,TableCode,MonthNumber,PeriodKey,Performers,Exclusive,Note`n96,S1,T1,13,,Performer One,yes,`n97,S1,T1,3,,,yes," -Encoding UTF8
        $m = Get-Rejection { Read-AccessInput -InputDir $d }
        if ($m -notlike '*MonthNumber 13 is not 1..12*' -or $m -notlike '*document 97 has no Performers*') { throw "csv: $m" }

        $ok = New-TempDir
        Set-Content (Join-Path $ok 'handoffs.csv') "DocumentId,SheetCode,TableCode,MonthNumber,PeriodKey,Performers,Exclusive,Note`n96,S1,T1,12,,Performer One,yes," -Encoding UTF8
        if (@((Read-AccessInput -InputDir $ok).Handoffs).Count -ne 1) { throw 'month 12 refused' }
    }
}
