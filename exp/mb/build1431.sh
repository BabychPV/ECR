export PATH="$(cygpath "$LOCALAPPDATA")/Microsoft/dotnet:$PATH" DOTNET_ROOT="$LOCALAPPDATA\\Microsoft\\dotnet" MSBUILDDISABLENODEREUSE=1 DOTNET_PROCESSOR_COUNT=3
for w in mb-1477 mb-1431; do cd /g/ecr-wt/$w; dotnet build src/Ecr.Api/Ecr.Api.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:RunAnalyzers=false -v q --nologo > build.log 2>&1; echo "$(date +%T) $w build rc $?"; done
