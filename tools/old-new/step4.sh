export MSYS_NO_PATHCONV=1; cd D:/ecr-measure
M=""; for f in Ecr_hot Ecr_archive Ecr_audit Ecr_idx; do M="$M, MOVE N'$f' TO N'D:\\ecr-measure\\data\\EcrMeasNew_$f.ndf'"; done
sqlcmd -S localhost -E -C -b -Q "RESTORE DATABASE EcrMeasNew FROM DISK=N'D:\\ecr-measure\\data\\meas-old.bak' WITH REPLACE, MOVE N'EcrMeasOld' TO N'D:\\ecr-measure\\data\\EcrMeasNew.mdf', MOVE N'EcrMeasOld_log' TO N'D:\\ecr-measure\\data\\EcrMeasNew_log.ldf'$M" | tail -1 || exit 1
date +%T
cd D:/ecr-measure/new; time powershell -NoProfile -ExecutionPolicy Bypass -File tools/setup-dev-db.ps1 -Server localhost -Database EcrMeasNew -Upgrade -DataPath 'D:\ecr-measure\data' -StartupTimeoutSec 900 2>&1 | tail -22
sqlcmd -S localhost -E -C -h -1 -W -d EcrMeasNew -Q "SET NOCOUNT ON; SELECT CONCAT('log MB ',size/128) FROM sys.database_files WHERE type=1; SELECT TOP 6 MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC; SELECT CONCAT('views ',COUNT(*)) FROM sys.views WHERE SCHEMA_NAME(schema_id)='rpt'; SELECT CONCAT('cells ',COUNT_BIG(*)) FROM doc.CellValue"
date +%T; echo STEP4-END
