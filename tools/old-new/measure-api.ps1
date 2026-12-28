# Old against new through the API: statements, pages and CPU of one call, from sys.dm_exec_query_stats of that database. Both apps on localhost.
# Usage: measure-api.ps1 -OldUrl http://localhost:5311 -NewUrl http://localhost:5312 -User x (password in ECR_MEAS_PASSWORD) -Ops ops.json [-Rounds 2]
param([string]$OldUrl,[string]$NewUrl,[string]$OldDb='EcrMeasOld',[string]$NewDb='EcrMeasNew',[string]$User,[string]$Ops='D:\ecr-measure\ops.json',[int]$Rounds=2,[string]$Out='D:\ecr-measure\api.csv')
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Net.Http
$sql=New-Object System.Data.SqlClient.SqlConnection 'Server=localhost;Database=master;Integrated Security=true;TrustServerCertificate=true;Application Name=ecr-measure'; $sql.Open()
function Get-CostSnap([string]$db){
  $k=$sql.CreateCommand(); $k.CommandTimeout=120
  $k.CommandText="SELECT CONVERT(varchar(140),s.sql_handle,1)+'|'+CAST(s.statement_start_offset AS varchar(12))+'|'+CONVERT(varchar(140),s.plan_handle,1), s.execution_count, s.total_logical_reads, s.total_worker_time, s.creation_time FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a WHERE a.attribute='dbid' AND CAST(a.value AS int)=DB_ID('$db')"
  $h=@{}; $r=$k.ExecuteReader(); while($r.Read()){ $h[$r.GetString(0)]=@([long]$r[1],[long]$r[2],[long]$r[3]) }; $r.Close(); $h }
function Get-CostDiff($a,$b){ $x=0;$y=0;$z=0; foreach($k in $b.Keys){ $p=$a[$k]; if(-not $p){$p=@(0,0,0)}; $x+=$b[$k][0]-$p[0]; $y+=$b[$k][1]-$p[1]; $z+=$b[$k][2]-$p[2] }; @($x,$y,[math]::Round($z/1000,1)) }
function Open-App([string]$url){ $h=New-Object System.Net.Http.HttpClientHandler; $h.UseCookies=$false; $h.UseProxy=$false
  $c=New-Object System.Net.Http.HttpClient $h; $c.BaseAddress=[Uri]"$url/"; $c.Timeout=[TimeSpan]::FromMinutes(10); $c.DefaultRequestHeaders.Add('Origin',$url)
  $b=@{UserName=$User;Password=$env:ECR_MEAS_PASSWORD}|ConvertTo-Json
  $r=$c.PostAsync('api/v1/login/local',(New-Object System.Net.Http.StringContent $b,([Text.Encoding]::UTF8),'application/json')).Result
  if(-not $r.IsSuccessStatusCode){ throw "sign in at $url : $([int]$r.StatusCode)" }
  # the session cookie is Secure and this is plain http on localhost: carried by hand
  $c.DefaultRequestHeaders.Add('Cookie',(($r.Headers.GetValues('Set-Cookie')|ForEach-Object{$_.Split(';')[0]}) -join '; ')); $c }
# {rv}: the version of the row as the client has it (rv = SELECT of a rowversion)
function Get-Rv([string]$db,[string]$q){ $k=$sql.CreateCommand(); $k.CommandText="USE [$db]; $q"; $v=[Convert]::ToBase64String([byte[]]$k.ExecuteScalar()); $k.CommandText='USE master'; [void]$k.ExecuteNonQuery(); $v }
function Invoke-Op($c,$op,[int]$n,[string]$db=''){ $rv=if($op.rv){Get-Rv $db $op.rv}else{''} $m=New-Object System.Net.Http.HttpMethod $op.method
  $q=New-Object System.Net.Http.HttpRequestMessage $m,($op.path -replace '\{n\}',$n)
  if($op.body){ $q.Content=New-Object System.Net.Http.StringContent (($op.body|ConvertTo-Json -Depth 12 -Compress) -replace '\{n\}',$n -replace '\{rv\}',$rv),([Text.Encoding]::UTF8),'application/json' }
  $r=$c.SendAsync($q).Result; $t=$r.Content.ReadAsStringAsync().Result; @([int]$r.StatusCode,$t) }
$apps=[ordered]@{ old=@((Open-App $OldUrl),$OldDb); new=@((Open-App $NewUrl),$NewDb) }
$rows=@(); $n=0
foreach($op in (Get-Content $Ops -Raw|ConvertFrom-Json)){ 
  if(-not $op.once){ foreach($w in $apps.Keys){ $n++; [void](Invoke-Op $apps[$w][0] $op $n $apps[$w][1]) } }
  for($i=1;$i -le $(if($op.once){1}else{$Rounds});$i++){ foreach($w in $apps.Keys){ $n++
    $a=Get-CostSnap $apps[$w][1]; $sw=[Diagnostics.Stopwatch]::StartNew(); $r=Invoke-Op $apps[$w][0] $op $n $apps[$w][1]; $sw.Stop(); Start-Sleep -Milliseconds 300; $d=Get-CostDiff $a (Get-CostSnap $apps[$w][1])
    $rows+=[pscustomobject]@{Op=$op.name;Side=$w;Round=$i;Http=$r[0];Bytes=$r[1].Length;Statements=$d[0];Pages=$d[1];CpuMs=$d[2];Ms=$sw.ElapsedMilliseconds}
    ($rows[-1].PSObject.Properties.Value -join ' | '); if($r[0] -ge 400){ '   '+$r[1].Substring(0,[Math]::Min(300,$r[1].Length)) } } } }
$rows|Export-Csv -NoTypeInformation -Encoding UTF8 $Out
