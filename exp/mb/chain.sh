#!/bin/bash
# after pr.sh: the closed-month check of #1469 on the copy
P=/c/ecr-wt/tb-out/yr/pr.log; C=/c/ecr-wt/tb-out/yr/close.txt; F=/g/ecr-wt/LOAD-RUNNING.txt
:
{ date; echo "owner: document-year/batch agent, closed-month check of #1469"; } > $F
powershell -NoProfile -ExecutionPolicy Bypass -File "G:\\ecr-wt\\exp-batch\\exp\\mb\\close.ps1" > $C 2>&1; echo "$(date +%T) chain done" >> $C; rm -f $F
