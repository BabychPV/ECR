#!/bin/bash
export PATH="$(cygpath "$LOCALAPPDATA")/Microsoft/dotnet:$PATH" DOTNET_ROOT="$LOCALAPPDATA\\Microsoft\\dotnet" MSBUILDDISABLENODEREUSE=1
export ECR_TEST_SQL="Server=localhost;Integrated Security=true;TrustServerCertificate=True"
L=/c/ecr-wt/tb-out/yr/t1431.log; : > $L; cd /g/ecr-wt/mb-1431
free(){ powershell -NoProfile -c "[int]((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory/1KB)" | tr -d '\r'; }
wait6(){ while f=$(free); [ "$f" -lt $1 ]; do echo "$(date +%T) waits, free $f MB" >> $L; sleep 20; done; echo "$(date +%T) free $f MB" >> $L; }
b(){ wait6 6000; dotnet build tests/$1/$1.csproj -c Debug -m:4 -p:UseSharedCompilation=false -p:RunAnalyzers=false -v q --nologo > build-$1.log 2>&1; echo "$(date +%T) build $1 rc $? errors $(grep -c ' error ' build-$1.log)" >> $L; }
t(){ dotnet test tests/$1/$1.csproj -c Debug --no-build --nologo --filter "$2" --logger "trx;LogFileName=$3.trx" --results-directory /c/ecr-wt/tb-out/yr/trx > /c/ecr-wt/tb-out/yr/$3.out 2>&1; echo "$(date +%T) test $3 rc $? $(grep -E 'Passed!|Failed!|Total' /c/ecr-wt/tb-out/yr/$3.out | tail -1)" >> $L; }
b Ecr.Infrastructure.Tests
t Ecr.Infrastructure.Tests "FullyQualifiedName~.RecalculationSwitchIntegrityTests|FullyQualifiedName~.CrossPeriodRecalculationSqlTests|FullyQualifiedName~.RecalculationAtomicVisibilityTests|FullyQualifiedName~.Hse400|FullyQualifiedName~.DocumentSourceState|FullyQualifiedName~.DocumentSourceIssues|FullyQualifiedName~.SourceImpactCascadeParityTests|FullyQualifiedName~.StaleApprovedDependentCheckTests|FullyQualifiedName~.YearPressSkipsUnchangedMonthsTests|FullyQualifiedName~.SourceDocumentSecondTemplateTests|FullyQualifiedName~.SourceEmptyMonthsTests|FullyQualifiedName~.CalcSubjectJobCacheScopeTests" infra
b Ecr.Api.Tests
t Ecr.Api.Tests "FullyQualifiedName~.RecalculationMonthLockedMidRunSqlTests|FullyQualifiedName~.RecalculationQuartzYearRunSqlTests|FullyQualifiedName~.SourceDocumentDependentsAcceptanceTests|FullyQualifiedName~.RecalculationAtomicOrchestratorSqlTests|FullyQualifiedName~.SourceDocumentSecondTemplate" api
b Ecr.Architecture.Tests
t Ecr.Architecture.Tests "FullyQualifiedName~Ecr" arch
echo "$(date +%T) t1431 done" >> $L
