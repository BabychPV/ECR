-- tools/e2e/pi-cell-binding-value.sql
-- integ-pi-binding-next AC-3 (D-603): згорнуте значення PI для однієї прив'язки комірки (ext.CellSourceValue) — те, що
-- кладе синк, — для src/Ecr.Web/e2e/piCellBindings.spec.ts («позначка в сітці, «Звідки це значення», ручне значення»).
--
-- ⛔ Лише ТИМЧАСОВА база стенда (tools/e2e-stand.ps1): продуктовий сід не змінюється, тестових ендпоінтів у продукті
-- немає (значення PI дає лише синк із PI, а стенд до PI не ходить).
-- ⚠ Сторож: без позначки Ecr_E2E_Temp на базі скрипт зупиняється — чужу базу він не чіпає.
--
-- Змінні sqlcmd: $(BindingId), $(TableInstanceId), $(PeriodKey) — числа з API сценарію; $(Value) — значення PI.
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

-- Підтвердження для повідомлення сценарію: що саме лежить у ext.CellSourceValue для цієї прив'язки.
SELECT CONCAT('seeded binding=', BindingId, ' instance=', TableInstanceId, ' period=', PeriodKey, ' value=', Value)
  FROM ext.CellSourceValue
 WHERE BindingId = $(BindingId);
