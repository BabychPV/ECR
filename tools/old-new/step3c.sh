export MSYS_NO_PATHCONV=1; cd D:/ecr-measure
Q="sqlcmd -S localhost -E -C -I -b -d EcrMeasOld -h -1 -W"
date +%T; $Q -Q "SET NOCOUNT ON; UPDATE doc.Project SET IsArchiving=1 WHERE Id=2; EXEC arc.usp_ArchiveYear 2,202701,202712" 2>&1 | tail -4 | cut -c1-600
date +%T; $Q -Q "SET NOCOUNT ON; SELECT CONCAT('live cells of 2027 ',COUNT_BIG(*)) FROM doc.CellValue WHERE PeriodKey BETWEEN 202701 AND 202712; SELECT CONCAT('live results of 2027 ',COUNT_BIG(*)) FROM calc.CalculationResult WHERE PeriodKey BETWEEN 202701 AND 202712; SELECT CONCAT('arc cells ',COUNT_BIG(*)) FROM arc.CellValue; SELECT CONCAT('arc results ',COUNT_BIG(*)) FROM arc.CalculationResult; UPDATE doc.Project SET IsArchiving=0 WHERE Id=2; UPDATE doc.Period SET State=1 WHERE ProjectId=1;"
$Q -Q "SET NOCOUNT ON; EXEC sp_updatestats" | tail -1
date +%T; sqlcmd -S localhost -E -C -b -Q "BACKUP DATABASE EcrMeasOld TO DISK=N'D:\ecr-measure\data\meas-old.bak' WITH INIT, COPY_ONLY, COMPRESSION" | tail -1 || exit 1
date +%T; echo STEP3-OK
sqlcmd -S localhost -E -C -h -1 -W -s"|" -d EcrMeasOld -Q "SET NOCOUNT ON; SELECT name, size/128, physical_name FROM sys.database_files"
