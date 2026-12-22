#!/bin/bash
# Prints each new COORDINATOR comment in issue #1466 and in open lane/pc3-* PRs once. Polling costs no tokens:
# Claude wakes only when a line is printed. Usage: bash watch_coordinator.sh [seconds between checks, default 180]
# gh must be on PATH, or set GH to its full path.
GH="${GH:-gh}"; REPO=BabychPV/ECR; EVERY="${1:-180}"; SEEN="${SEEN_FILE:-$HOME/.ecr-pc3-seen}"; touch "$SEEN"
"$GH" auth status >/dev/null 2>&1 || { echo "ERROR: gh is not signed in (gh auth login)"; exit 1; }
Q='.[]|select(.author.login=="BabychPV")|select(.body|split("\n")[0]|test("COORDINATOR[: ]"))|select(.body|split("\n")[0]|test("FOR COORDINATOR")|not)|"\(.url) \(.body|split("\n")[0]|.[0:140])"'
fails=0
while true; do
  if out=$("$GH" issue view 1466 -R $REPO --json comments -q ".comments|$Q" 2>/dev/null); then fails=0; else fails=$((fails+1)); [ $fails -eq 5 ] && echo "ERROR: GitHub did not answer 5 times in a row"; fi
  prs=$("$GH" pr list -R $REPO --state all --limit 60 --json headRefName,comments -q ".[]|select(.headRefName|startswith(\"lane/pc3-\"))|.comments|$Q" 2>/dev/null)
  printf '%s\n%s\n' "$out" "$prs" | while read -r line; do
    [ -n "$line" ] && ! grep -qxF "$line" "$SEEN" && { echo "$line"; echo "$line" >> "$SEEN"; }
  done
  sleep "$EVERY"
done
