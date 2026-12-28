# First plans of report views, old against new in turn. Reads only; clears the plan cache of the two measured databases only.
# Usage: measure-views.ps1 -Old EcrMeasOld -New EcrMeasNew [-Top 5] [-Rounds 2] [-Where '_PeriodKey = 202603'] -Out file.csv
param([string]$Server='localhost',[string]$Old='EcrMeasOld',[string]$New='EcrMeasNew',[int]$Top=5,[int]$Rounds=2,[string]$Where='',[string]$Column='',[string[]]$Views=@(),[int]$TimeoutSec=300,[string]$Out='D:\ecr-measure\views.csv')
$ErrorActionPreference='Stop'
function Open-Db([string]$db){ $c=New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$db;Integrated Security=true;TrustServerCertificate=true;Application Name=ecr-measure"; $c.Open(); $c }
function Read-One($c,[string]$sql){ $k=$c.CreateCommand(); $k.CommandText=$sql; $k.CommandTimeout=600; $k.ExecuteScalar() }
$co=Open-Db $Old
if($Views.Count -eq 0){
  $k=$co.CreateCommand(); $k.CommandText="SELECT TOP ($Top) v.name FROM sys.views v JOIN sys.columns c ON c.object_id=v.object_id WHERE SCHEMA_NAME(v.schema_id)='rpt' GROUP BY v.name ORDER BY COUNT(*) DESC, v.name"
  $r=$k.ExecuteReader(); while($r.Read()){ $Views+=$r.GetString(0) }; $r.Close()
}
$co.Close()
$rows=New-Object System.Collections.ArrayList
foreach($v in $Views){ foreach($shape in $(if($Column){,'one'}else{'star','one'})){ for($n=1;$n -le $Rounds;$n++){ foreach($db in $Old,$New){
  $c=Open-Db $db
  $o=[ordered]@{View=$v;Shape=$shape;Round=$n;Db=$db;Cols='';Rows='';CompileCpuMs='';CompileMemKB='';AskedKB='';UsedKB='';Reads='';CpuMs='';Ms='';Error=''}
  try{
    $cols=Read-One $c "SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'rpt.[$v]')"; $o.Cols=$cols
    if($cols -eq 0){ throw 'view is missing' }
    # the last column that is not a key: one real value of the table
    $one=Read-One $c "SELECT TOP (1) QUOTENAME(name) FROM sys.columns WHERE object_id=OBJECT_ID(N'rpt.[$v]') AND name NOT LIKE '[_]%' ORDER BY column_id DESC"
    if($Column){ $one=$Column }
    $list= if($shape -eq 'star'){'*'}else{$one}
    $w= if($Where){" WHERE $Where"}else{''}
    [void](Read-One $c 'ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; SELECT 1')
    $k=$c.CreateCommand(); $k.CommandTimeout=$TimeoutSec
    $k.CommandText="SET STATISTICS XML ON;"; [void]$k.ExecuteNonQuery()
    $k.CommandText="SELECT $list FROM rpt.[$v]$w"
    $sw=[Diagnostics.Stopwatch]::StartNew(); $r=$k.ExecuteReader(); $cnt=0; $xml=$null
    do{ if($r.FieldCount -eq 1 -and $r.GetName(0) -like '*Showplan*'){ if($r.Read()){ $xml=[xml]$r.GetString(0) } } else { while($r.Read()){ $cnt++ } } }while($r.NextResult())
    $r.Close(); $sw.Stop()
    $q=$xml.GetElementsByTagName('QueryPlan')[0]
    $o.Rows=$cnt; $o.Ms=$sw.ElapsedMilliseconds; $o.CompileCpuMs=$q.CompileCPU; $o.CompileMemKB=$q.CompileMemory
    if($q.MemoryGrantInfo){ $o.AskedKB=$q.MemoryGrantInfo.RequestedMemory; $o.UsedKB=$q.MemoryGrantInfo.MaxUsedMemory }
    if($q.QueryTimeStats){ $o.CpuMs=$q.QueryTimeStats.CpuTime }
    $sum=0; foreach($x in $xml.GetElementsByTagName('RunTimeCountersPerThread')){ if($x.ActualLogicalReads){ $sum+=[long]$x.ActualLogicalReads } }; $o.Reads=$sum
  }catch{ $o.Error=$_.Exception.Message.Split("`n")[0] }
  finally{ $c.Close() }
  [void]$rows.Add([pscustomobject]$o); ($o.Values -join ' | ')
}}}}
$rows | Export-Csv -NoTypeInformation -Encoding UTF8 $Out
