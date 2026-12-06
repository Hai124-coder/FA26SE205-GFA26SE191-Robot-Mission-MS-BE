# Sao chep database chung (SharedConnection, CHI DOC) sang ban thu (DefaultConnection).
#   -Mode Dump     chi doc database chung, ghi file dump ra may, khong cham ban thu
#   -Mode Plan     chi in lenh restore va thong ke trong file dump
#   -Mode Restore  GHI vao ban thu; chi chay sau khi nguoi phu trach dong y
# -Source/-Target doi nguon va dich, vd ban thu sang Postgres cuc bo (docs/06 3.14):
#   -Source DefaultConnection -Target LocalConnection. Dich khong bao gio la SharedConnection.
# Khong in chuoi ket noi, host, user hay mat khau.
param(
    [Parameter(Mandatory = $true)][ValidateSet('Dump', 'Plan', 'Restore')][string]$Mode,
    # Pooler khong nhan co read-only: chap nhan dua vao transaction READ ONLY ma pg_dump tu mo (duyet 30/11/2026).
    [switch]$PgDumpTransactionOnly,
    [string]$DumpDir = 'D:\RMMS\_db-dump',
    [string]$Source = 'SharedConnection',
    [string]$Target = 'DefaultConnection',
    [string]$PgBin = 'C:\Program Files\PostgreSQL\17\bin'
)
$ErrorActionPreference = 'Stop'
$secretsId = 'fb9f8ab8-2b05-4cf6-afdf-73e509c2dfcc'
$dumpFile = Join-Path $DumpDir (($Source -replace 'Connection$', '').ToLower() + '.dump')
$listFile = Join-Path $DumpDir 'restore.list'

function Get-Conn([string]$name) {
    $path = Join-Path $env:APPDATA "Microsoft\UserSecrets\$secretsId\secrets.json"
    $json = [IO.File]::ReadAllText($path) | ConvertFrom-Json
    $value = $json."ConnectionStrings:$name"
    if (-not $value -and $json.ConnectionStrings) { $value = $json.ConnectionStrings.$name }
    if (-not $value) { throw "Chua co ConnectionStrings:$name" }
    if ($value -match '^postgres(ql)?://') { throw "${name}: can dang Host=...;Username=..." }
    $b = New-Object System.Data.Common.DbConnectionStringBuilder
    try { $b.set_ConnectionString($value) } catch { throw "${name}: khong doc duoc chuoi ket noi" }
    $pick = { param($keys) foreach ($k in $keys) { if ($b.ContainsKey($k)) { return [string]$b[$k] } }; return $null }
    $c = @{
        Host = & $pick @('Host', 'Server'); Port = & $pick @('Port'); Db = & $pick @('Database', 'DB')
        User = & $pick @('Username', 'User Id', 'User'); Pw = & $pick @('Password', 'Pwd')
    }
    $c.Local = $c.Host -in @('127.0.0.1', 'localhost', '::1')
    $c.Ssl = $(if ($c.Local) { 'disable' } else { 'require' })
    if (-not $c.Port) { $c.Port = '5432' }
    if (-not $c.Db) { $c.Db = 'postgres' }
    if (-not $c.Host -or -not $c.User -or (-not $c.Pw -and -not $c.Local)) { throw "${name}: thieu Host, Username hoac Password" }
    if ($c.Port -eq '6543') { throw "${name}: dang dung Transaction pooler 6543, can Session pooler 5432" }
    return $c
}

function Hide-Secret([string]$text, $conn) {
    if ($conn) { foreach ($s in @($conn.Pw, $conn.User, $conn.Host)) { if ($s) { $text = $text.Replace($s, '***') } } }
    return ($text -replace '\d{1,3}(\.\d{1,3}){3}', '***')
}

# Chay tool PostgreSQL; bien moi truong chi ton tai trong tien trinh con.
function Invoke-Pg([string]$exe, [string]$arguments, $conn, [string]$options, [string]$stdin, [scriptblock]$onLine) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $PgBin $exe
    $psi.Arguments = $arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    foreach ($k in @('PGOPTIONS', 'PGSERVICE', 'PGPASSFILE')) { if ($psi.EnvironmentVariables.ContainsKey($k)) { $psi.EnvironmentVariables.Remove($k) } }
    if ($conn) {
        $psi.EnvironmentVariables['PGHOST'] = $conn.Host
        $psi.EnvironmentVariables['PGPORT'] = $conn.Port
        $psi.EnvironmentVariables['PGUSER'] = $conn.User
        if ($conn.Pw) { $psi.EnvironmentVariables['PGPASSWORD'] = $conn.Pw }
        $psi.EnvironmentVariables['PGDATABASE'] = $conn.Db
        $psi.EnvironmentVariables['PGSSLMODE'] = $conn.Ssl
        $psi.EnvironmentVariables['PGCLIENTENCODING'] = 'UTF8'
        if ($options) { $psi.EnvironmentVariables['PGOPTIONS'] = $options }
    }
    $p = [Diagnostics.Process]::Start($psi)
    $err = $p.StandardError.ReadToEndAsync()
    if ($stdin) { $p.StandardInput.Write($stdin) }
    $p.StandardInput.Close()
    $out = ''
    if ($onLine) { while ($null -ne ($line = $p.StandardOutput.ReadLine())) { & $onLine $line } }
    else { $out = $p.StandardOutput.ReadToEnd() }
    $p.WaitForExit()
    if ($p.ExitCode -ne 0) { throw ("$exe loi ({0}): {1}" -f $p.ExitCode, (Hide-Secret $err.Result $conn)) }
    return $out
}

$readOnly = '-c default_transaction_read_only=on'
if ($Target -eq 'SharedConnection') { throw 'Khong bao gio ghi vao SharedConnection. Dung.' }
$same = { param($a, $b) $a.Host -eq $b.Host -and $a.User -eq $b.User -and $a.Db -eq $b.Db }
$sharedDb = Get-Conn 'SharedConnection'
$shared = Get-Conn $Source
$trial = Get-Conn $Target
if (& $same $sharedDb $trial) { throw "$Target tro vao database chung (SharedConnection). Dung." }
if (& $same $shared $trial) { throw "$Source va $Target tro cung mot database. Dung." }
Write-Output "Nguon $Source, dich $Target`: da co, khac nhau, dich khong phai database chung."

# Dem dong COPY ngay trong file dump (khong in du lieu).
function Get-DumpCounts {
    $script:counts = @{}; $script:cur = $null
    Invoke-Pg 'pg_restore.exe' "--data-only -f - `"$dumpFile`"" $null '' '' {
        param($line)
        if ($script:cur) {
            if ($line -eq '\.') { $script:cur = $null } else { $script:counts[$script:cur]++ }
        }
        elseif ($line -cmatch '^COPY public\."?([^" ]+)"? \(.*\) FROM stdin;$') { $script:cur = $Matches[1]; $script:counts[$script:cur] = 0 }
    } | Out-Null
    return $script:counts
}

function Write-List {
    $toc = Invoke-Pg 'pg_restore.exe' "-l `"$dumpFile`"" $null '' '' $null
    $kept = @(); $dropped = @()
    foreach ($line in ($toc -split "`r?`n")) {
        if ($line -match '^\d+; \d+ \d+ (SCHEMA - public|COMMENT - SCHEMA public|ACL - SCHEMA public|DEFAULT ACL )') { $dropped += ($line -replace '^[^ ]+ \d+ \d+ ', '') }
        else { $kept += $line }
    }
    [IO.File]::WriteAllLines($listFile, $kept, (New-Object Text.UTF8Encoding($false)))
    return $dropped
}

$restoreArgs = "--single-transaction --exit-on-error --no-owner -L `"$listFile`" -d {0} `"$dumpFile`""

switch ($Mode) {
    'Dump' {
        New-Item -ItemType Directory -Force $DumpDir | Out-Null
        $sql = @'
\set ON_ERROR_STOP on
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT 'default_read_only=' || current_setting('default_transaction_read_only');
SELECT 'version=' || current_setting('server_version');
SELECT 'bang=' || count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public' AND c.relkind='r';
SELECT 'enum=' || count(*) FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace WHERE n.nspname='public' AND t.typtype='e';
SELECT 'outbox_cho_gui=' || count(*) FROM public."RobotCommandOutbox" WHERE "Status" IN ('PENDING','PROCESSING');
ROLLBACK;
'@
        $out = Invoke-Pg 'psql.exe' '-X -q -A -t' $shared $readOnly $sql $null
        Write-Output $out.Trim()
        if ($out -notmatch 'default_read_only=on' -and -not $PgDumpTransactionOnly) { throw 'Pooler khong nhan default_transaction_read_only. Dung, chua dump.' }
        if ($out -notmatch 'outbox_cho_gui=0') { throw 'Outbox con lenh cho gui. Dung, chua dump.' }
        Invoke-Pg 'pg_dump.exe' "-Fc -n public --no-owner --exclude-table-data=public.\`"RefreshTokens\`" -f `"$dumpFile`"" $shared $readOnly '' $null | Out-Null
        Write-Output ("Da dump: {0} ({1:N0} byte)" -f $dumpFile, (Get-Item $dumpFile).Length)
    }
    'Restore' {
        $n = (Invoke-Pg 'psql.exe' '-X -q -A -t' $trial $readOnly "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public';`n" $null).Trim()
        if ($n -ne '0') { throw "Ban thu khong trong ($n doi tuong trong public). Dung." }
        Write-List | Out-Null
        if ($trial.Local) {
            # Role cua Supabase ma schema tham chieu (nhu ApiFixture); quyen khong chep (--no-acl).
            Invoke-Pg 'psql.exe' '-X -q -v ON_ERROR_STOP=1' $trial '' "CREATE ROLE anon; CREATE ROLE authenticated; CREATE ROLE service_role; CREATE ROLE supabase_admin;`n" $null | Out-Null
            $restoreArgs = $restoreArgs.Replace('--no-owner', '--no-owner --no-acl')
        }
        # -d nhan ten database; host, user, mat khau qua bien moi truong.
        Invoke-Pg 'pg_restore.exe' ($restoreArgs -f $trial.Db) $trial '' '' $null | Out-Null
        Write-Output 'Restore xong.'
    }
}
if ($Mode -ne 'Restore') {
    if (-not (Test-Path $dumpFile)) { throw 'Chua co file dump.' }
    $dropped = Write-List
    Write-Output 'TOC bo qua:'; $dropped | Sort-Object -Unique | ForEach-Object { "  $_" }
    $c = Get-DumpCounts
    Write-Output ("So dong trong dump ({0} bang):" -f $c.Count)
    $c.GetEnumerator() | Sort-Object Name | ForEach-Object { "  {0} = {1}" -f $_.Name, $_.Value }
    Write-Output ("Lenh restore: pg_restore " + ($restoreArgs -f "<database cua $Target>"))
}
