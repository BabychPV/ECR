param([string]$Files,[string]$Out)
[Diagnostics.Process]::GetCurrentProcess().PriorityClass='Idle'; [Diagnostics.Process]::GetCurrentProcess().ProcessorAffinity=0x800
$s='C:\Program Files\Microsoft SQL Server\170\Shared'; $env:PATH="$s;$env:PATH"; $dll="$s\Microsoft.SqlServer.XEvent.Linq.dll"; [Reflection.Assembly]::LoadFrom($dll) | Out-Null
$core=Get-ChildItem $s -Filter 'Microsoft.SqlServer.XE*.dll' | % FullName
$code=@"
using System; using System.IO; using System.Linq; using System.Collections.Generic; using System.Text.RegularExpressions; using Microsoft.SqlServer.XEvent.Linq;
public static class XeAgg {
 static double D(PublishedEvent e,string n){ PublishedEventField f; return e.Fields.TryGetValue(n,out f)&&f.Value!=null?Convert.ToDouble(f.Value):0; }
 public static void Run(string pat,string outp){
  var g=new Dictionary<string,double[]>(); var tot=new double[5]; DateTimeOffset a=DateTimeOffset.MaxValue,b=DateTimeOffset.MinValue;
  using(var q=new QueryableXEventData(pat)) foreach(PublishedEvent e in q){ PublishedEventField f; string t=null; if(e.Fields.TryGetValue("statement",out f)||e.Fields.TryGetValue("batch_text",out f)) t=Convert.ToString(f.Value); t=t??"?";
   int i=t.IndexOf("N'"); if(t.StartsWith("exec sp_executesql")&&i>0) t=t.Substring(i+2); t=Regex.Replace(t.Length>4000?t.Substring(0,4000):t,@"\s+"," "); int p=t.IndexOf("',N'"); if(p>0) t=t.Substring(0,p); t=Regex.Replace(t,@"\d+","#"); 
   var v=new double[]{1,D(e,"duration")/1000,D(e,"cpu_time")/1000,D(e,"logical_reads"),D(e,"physical_reads")}; double[] x; if(!g.TryGetValue(t,out x)) g[t]=x=new double[5]; for(int k=0;k<5;k++){x[k]+=v[k];tot[k]+=v[k];} if(e.Timestamp<a)a=e.Timestamp; if(e.Timestamp>b)b=e.Timestamp; }
  using(var w=new StreamWriter(outp)){ w.WriteLine("TOTAL|"+string.Join("|",tot.Select(z=>z.ToString("0")))+"|"+a+" .. "+b); foreach(var k in g.OrderByDescending(z=>z.Value[2]).Take(400)) w.WriteLine(string.Join("|",k.Value.Select(z=>z.ToString("0")))+"|"+k.Key.Substring(0,Math.Min(900,k.Key.Length)).Replace("|","/")); } } }
"@
Add-Type -TypeDefinition $code -ReferencedAssemblies (@($core) + 'System.Core'); [XeAgg]::Run($Files,$Out); 'ok'
