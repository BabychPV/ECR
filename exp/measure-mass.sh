# batch measurement, ~25-30 min; start only on the coordinator's word. MY_TURN=1 overrides the flag file.
cd /g/ecr-wt/exp-batch/exp/Batch; export DOTNET_ROOT="$LOCALAPPDATA\\Microsoft\\dotnet" DOTNET_gcServer=1 EXP_FAST=1
[ -e /g/ecr-wt/LOAD-RUNNING.txt ] && [ "$MY_TURN" != 1 ] && { echo "LOAD-RUNNING: not started"; exit 9; }
X=bin/Release/net10.0/Batch.exe; T=96,206,207,208,209,210,211,212,213,214
F="sql:SELECT Id FROM doc.Document WHERE ProjectId=1 AND TemplateId=1"
r(){ o=$1; l=$2; shift 2; echo "start $(date +%T)" > m_$o.txt; timeout $l $X "$@" >> m_$o.txt 2>&1; echo "end $(date +%T) rc $?" >> m_$o.txt; }
r one    120 --docs 96 --threads 1 --par 4 --chunk 1 --warm 3 --runs 5
r ten    240 --docs $T --threads 1,2,4,8 --readers 2 --chunk 2 --warm 2 --runs 3
r fifty  420 --docs "$F" --threads 8,4,2,1,10 --readers 2 --chunk 2 --warm 1 --runs 1
r chunk1 120 --docs "$F" --threads 8 --readers 2 --chunk 1 --warm 1 --runs 2
r chunk5 120 --docs "$F" --threads 8 --readers 2 --chunk 5 --warm 1 --runs 2
r chunk10 120 --docs "$F" --threads 8 --readers 2 --chunk 10 --warm 1 --runs 2
r auto5  150 --docs "$F" --threads 8 --readers 2 --chunk 5 --plan auto --warm 1 --runs 1
r read1  120 --docs "$F" --threads 8 --readers 1 --chunk 2 --warm 1 --runs 1
r read4  120 --docs "$F" --threads 8 --readers 4 --chunk 2 --writers 4 --warm 1 --runs 2
r mixed  120 --docs 93,98,$T --threads 4 --readers 2 --chunk 2 --warm 2 --runs 3
echo done $(date +%T)
