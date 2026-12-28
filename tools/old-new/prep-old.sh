set -e
export DOTNET_CLI_UI_LANGUAGE=en NUGET_XMLDOC_MODE=skip
cd D:/ecr-measure/old
dotnet build tools/Ecr.DataGen/Ecr.DataGen.csproj -v q --nologo -m:10 2>&1 | tail -4
dotnet build src/Ecr.Api/Ecr.Api.csproj -v q --nologo -m:10 2>&1 | tail -4
powershell -NoProfile -ExecutionPolicy Bypass -File tools/setup-dev-db.ps1 -Server localhost -Database EcrMeasOld -Documents 6 -SmallFiles -DataPath 'D:\ecr-measure\data' -StartupTimeoutSec 240 2>&1 | tail -25
sqlcmd -S localhost -E -C -d EcrMeasOld -h -1 -W -Q "SET NOCOUNT ON; SELECT CONCAT(s.name,'.',t.name,' ',SUM(p.rows)) FROM sys.partitions p JOIN sys.tables t ON t.object_id=p.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE p.index_id<2 GROUP BY s.name,t.name HAVING SUM(p.rows)>50 ORDER BY SUM(p.rows) DESC"
cd D:/ecr-measure/new
dotnet build src/Ecr.Api/Ecr.Api.csproj -v q --nologo -m:10 2>&1 | tail -4
