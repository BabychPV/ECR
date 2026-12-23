# part 1: main x1, main+#1468 x2. usage: day.sh
cd /g/ecr-wt/exp-batch/exp/mb; F=/g/ecr-wt/LOAD-RUNNING.txt; L=/c/ecr-wt/tb-out/yr/day.log
one(){ [ $(date +%H%M) -ge 1900 ] && { echo "$(date +%T) $2 skipped, no time" >> $L; return; }; bash health.sh >> $L || return; echo "$(date +%T) start $2" >> $L; powershell -NoProfile -ExecutionPolicy Bypass -File yr-measure.ps1 -Root "G:\\ecr-wt\\$1" -Tag $2 >> $L 2>&1; echo "$(date +%T) end $2 rc $?" >> $L; }
one mb-main main1; one mb-1468 p1468; one mb-1477 p1477a; one mb-1477 p1477b; bash health.sh >> $L; echo "$(date +%T) part 1 done" >> $L
