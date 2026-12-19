-- tools/e2e/pi-cell-binding-value.sql
-- integ-pi-binding-next AC-3 (D-603): an aggregated PI value for one cell binding (ext.CellSourceValue), as the sync
-- puts it, for src/Ecr.Web/e2e/piCellBindings.spec.ts (grid mark, "Where does this value come from", manual value).
--
-- ⛔ Only the stand's TEMPORARY database (tools/e2e-stand.ps1): the product seed does not change, the product has no test
-- endpoints (only the sync with PI writes PI values, and the stand does not talk to PI).
-- ⚠ Guard: without the Ecr_E2E_Temp mark on the database the script stops — it does not touch another database.
--
-- sqlcmd variables: $(BindingId), $(TableInstanceId), $(PeriodKey) are numbers from the scenario's API; $(Value) is the PI value.
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50603, 'pi-cell-binding-value: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

IF NOT EXISTS (SELECT 1 FROM ext.CellSourceBinding WHERE Id = $(BindingId) AND IsActive = 1)
    THROW 50603, 'pi-cell-binding-value: active binding not found', 1;

DECLARE @period int = $(PeriodKey);
DECLARE @from datetime2(3) = DATEFROMPARTS(@period / 100, @period % 100, 1);
DECLARE @to datetime2(3) = DATEADD(MONTH, 1, @from);

DELETE FROM ext.CellSourceValue
 WHERE BindingId = $(BindingId) AND TableInstanceId = $(TableInstanceId) AND PeriodKey = @period;

INSERT INTO ext.CellSourceValue (BindingId, TableInstanceId, PeriodKey, Value, PercentGood, PointCount, WindowStartUtc, WindowEndUtc, FoldedAt)
VALUES ($(BindingId), $(TableInstanceId), @period, $(Value), 100, 31, @from, @to, SYSUTCDATETIME());

-- Confirmation for the scenario's message: what exactly is stored in ext.CellSourceValue for this binding.
SELECT CONCAT('seeded binding=', BindingId, ' instance=', TableInstanceId, ' period=', PeriodKey, ' value=', Value)
  FROM ext.CellSourceValue
 WHERE BindingId = $(BindingId);
