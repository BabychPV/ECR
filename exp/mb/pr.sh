#!/bin/bash
# after the batches: build main 895e79998, +#1469, +#1431, then measure
export PATH="$(cygpath "$LOCALAPPDATA")/Microsoft/dotnet:$PATH" DOTNET_ROOT="$LOCALAPPDATA\\Microsoft\\dotnet" MSBUILDDISABLENODEREUSE=1 DOTNET_PROCESSOR_COUNT=4
L=/c/ecr-wt/tb-out/yr/pr.log; cd /g/ecr-wt/exp-batch/exp/mb
for w in mb-main mb-1468 mb-1431; do ( cd /g/ecr-wt/$w; dotnet build src/Ecr.Api/Ecr.Api.csproj -c Release -m:2 -p:UseSharedCompilation=false -p:RunAnalyzers=false -v q --nologo > build.log 2>&1; echo "$(date +%T) $w $(git log -1 --format=%h) build rc $?" ) >> $L; done
powershell -NoProfile -ExecutionPolicy Bypass -File pr.ps1 >> $L 2>&1; echo "$(date +%T) pr done" >> $L
