export PATH="$(cygpath "$LOCALAPPDATA")/Microsoft/dotnet:/c/Users/Babyc/.dotnet/tools:/c/Program Files/Microsoft Visual Studio/2022/Enterprise/Common7/IDE/CommonExtensions/Microsoft/TeamFoundation/Team Explorer/Git/cmd:$PATH" DOTNET_ROOT="$LOCALAPPDATA\\Microsoft\\dotnet" MSBUILDDISABLENODEREUSE=1 DOTNET_PROCESSOR_COUNT=3
free(){ powershell -NoProfile -c "[int]((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory/1KB)" | tr -d '\r'; }
for w in mb-main mb-1468 mb-1431; do
  cd /g/ecr-wt/$w; [ -f src/Ecr.Api/bin/Release/net10.0/Ecr.Api.dll ] && continue
  while f=$(free); [ "$f" -lt 4500 ]; do echo "$(date +%T) $w waits, free $f MB"; sleep 30; done
  echo "$(date +%T) $w builds, free $f MB"
  dotnet build src/Ecr.Api/Ecr.Api.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:RunAnalyzers=false -v q --nologo > build.log 2>&1; echo "$(date +%T) $w rc $? $(grep -c ' error ' build.log)"
  if [ $w = mb-main ]; then dotnet ef migrations script --idempotent --no-build --configuration Release --project src/Ecr.Infrastructure --startup-project src/Ecr.Infrastructure --output migration.sql > ef.log 2>&1; echo "ef rc $?"; ls -la migration.sql; fi
done; echo all done
