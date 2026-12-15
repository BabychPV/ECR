-- tools/data-fixes/normalize-blank-cells.sql
-- ✎ fx-issues-counters-1215 (координатор 15.12: «без ручного UPDATE на live — загальним кроком, ідемпотентно, без id»).
-- Комірки з текстом із самих пробілів ('' чи '   ') і без іншого значення, записані як ЗАПОВНЕНІ (IsEmpty = 0), стають
-- явною порожнечею — тим станом, який бачить людина в сітці. Після lane запис сам так нормалізує
-- (CellValueData.Normalized), а сервер і без цього кроку читає їх як «не заповнено» (CellValueData.IsEmptyOrBlank), тож
-- крок — прибирання старих даних, від нього не залежить коректність.
--
-- ⛔ Огляд L (п. 1): лише місяці аркушів, які НЕ подано й не затверджено (wf.ApprovalState.Status 1 = Submitted,
-- 2 = Approved — DocumentStatus). Подані/затверджені дані не чіпаються (зрізи подання й так читають пробіли порожнечею —
-- SubmissionPayload.Canonical, — тож і там фантомної зміни немає). arc.* не чіпається.
--
-- ⛔ Огляд L (п. 3): «пробіл» — рівно набір .NET Char.IsWhiteSpace (string.IsNullOrWhiteSpace на сервері):
-- U+0009–U+000D, U+0020, U+0085, U+00A0, U+1680, U+2000–U+200A, U+2028, U+2029, U+202F, U+205F, U+3000.
--
-- Порядок у вікні: після розгортання, будь-коли; повторний запуск — 0 рядків. Пише пакетами по @Batch (короткі блокування).
-- Без аудиту комірок навмисно: видиме значення не змінюється (порожнє лишається порожнім).
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Batch int = 5000;
DECLARE @Done int = 1;
DECLARE @Total int = 0;
DECLARE @Ws nvarchar(40) =
      NCHAR(9) + NCHAR(10) + NCHAR(11) + NCHAR(12) + NCHAR(13) + NCHAR(32) + NCHAR(133) + NCHAR(160) + NCHAR(5760)
    + NCHAR(8192) + NCHAR(8193) + NCHAR(8194) + NCHAR(8195) + NCHAR(8196) + NCHAR(8197) + NCHAR(8198) + NCHAR(8199)
    + NCHAR(8200) + NCHAR(8201) + NCHAR(8202) + NCHAR(8232) + NCHAR(8233) + NCHAR(8239) + NCHAR(8287) + NCHAR(12288);

SELECT COUNT(*) AS BlankCellsBefore
  FROM doc.CellValue AS cv
  JOIN doc.TableRow      AS r  ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
  JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
  JOIN cfg.TableDef      AS td ON td.Id = ti.TableDefId
 WHERE cv.IsEmpty = 0
   AND cv.ValueString IS NOT NULL AND TRIM(@Ws FROM cv.ValueString) = N''
   AND cv.ValueNumeric IS NULL AND cv.ValueDate IS NULL AND cv.ValueBool IS NULL
   AND cv.ValueRegistryEntryId IS NULL AND cv.ValueUnitId IS NULL
   AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                    WHERE a.DocumentId = ti.DocumentId AND a.SheetDefId = td.SheetDefId AND a.PeriodKey = cv.PeriodKey
                      AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                      AND a.Status IN (1, 2));

WHILE @Done > 0
BEGIN
    UPDATE TOP (@Batch) cv
       SET ValueString = NULL, IsEmpty = 1
      FROM doc.CellValue AS cv
      JOIN doc.TableRow      AS r  ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
      JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
      JOIN cfg.TableDef      AS td ON td.Id = ti.TableDefId
     WHERE cv.IsEmpty = 0
       AND cv.ValueString IS NOT NULL AND TRIM(@Ws FROM cv.ValueString) = N''
       AND cv.ValueNumeric IS NULL AND cv.ValueDate IS NULL AND cv.ValueBool IS NULL
       AND cv.ValueRegistryEntryId IS NULL AND cv.ValueUnitId IS NULL
       AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                        WHERE a.DocumentId = ti.DocumentId AND a.SheetDefId = td.SheetDefId AND a.PeriodKey = cv.PeriodKey
                          AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                          AND a.Status IN (1, 2));
    SET @Done = @@ROWCOUNT;
    SET @Total += @Done;
END;

SELECT @Total AS BlankCellsNormalized;
