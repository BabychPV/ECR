# everything of the 15:55-19:30 slot, in order
cd /g/ecr-wt/exp-batch/exp/mb; L=/c/ecr-wt/tb-out/yr/day.log; F=/g/ecr-wt/LOAD-RUNNING.txt; db=EcrScratch_yr1222
say(){ echo "$(date +%T) $*" >> $L; }
q(){ timeout 60 sqlcmd -S localhost -E -d $db -h -1 -W -Q "set nocount on; $1" | tr -d '\r '; }
trap 'rm -f $F' EXIT
while [ $(date +%H%M) -lt 1555 ]; do sleep 5; done
{ date; echo "owner: document-year/batch agent, until 19:30 at the latest"; } > $F; say "slot starts"; bash health.sh >> $L
# build #1431 + main while the views job runs on the copy: neither is measured
( bash build1431.sh >> $L 2>&1 ) & B=$!
powershell -NoProfile -ExecutionPolicy Bypass -File views.ps1 >> $L 2>&1; say "views rc $?"; wait $B
bash day.sh
[ $(date +%H%M) -lt 1845 ] && { bash health.sh >> $L; say "mass experiment"; MY_TURN=1 bash ../measure.sh >> $L 2>&1; say "mass done"; }
[ $(date +%H%M) -lt 1900 ] && { bash health.sh >> $L; say "part 3"; powershell -NoProfile -ExecutionPolicy Bypass -File part3.ps1 >> $L 2>&1; }
say "slot done"
