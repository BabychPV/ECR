# Old against new on a generated database

`compare.sh <sha>` restores the filled database twice, updates one copy to `<sha>`, measures report views and API calls in turn (old, new) and prints
one table; what is more than 20 % worse comes first. Its parts were run on 2026-12-27 for `b79212411` against `141f7b1d7`; the whole command has not been run yet.

The scripts expect the folder `D:/ecr-measure` with: `old` and `new` (worktrees), `data/meas-old.bak`, and these files beside them. Making the data again:

1. `prep-old.sh`: builds both, `tools/setup-dev-db.ps1 -Documents 6 -SmallFiles` for the database `EcrMeasOld`. In both worktrees that script builds one
   project instead of the solution (the `sed` line in `compare.sh`; do the same in `old` before the first run).
2. `Ecr.DataGen --documents 2 --fill 90 --year 2027` into the same database: the project that goes to the archive.
3. `fill.sql`, `EXEC rpt.usp_GenerateTemplateViews`, `users.sql`, then set project 2 to status 4 and run `step3c.sh` (archive, statistics, backup).
   The archive of 4.1 million cells takes about 6 minutes and must not be cut off.
4. `ptype.sql` is applied by `compare.sh` after each restore.

`run-api.sh` wants the test password in `ECR_MEAS_PASSWORD`. All values are invented. The ids in `ops-*.json` belong to this data.
Not covered: the recalculation itself (no formulas, no bindings), an issues list with rows, SQL Server 2019 and 2025.
