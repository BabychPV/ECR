-- tools/data-fixes/normalize-blank-cells.sql
-- ✎ fx-issues-counters-1215 (координатор 15.12: «без ручного UPDATE на live — загальним кроком, ідемпотентно, без id»).
-- Комірки з текстом із самих пробілів ('' чи '   ') і без іншого значення, записані як ЗАПОВНЕНІ (IsEmpty = 0), стають
-- явною порожнечею — тим станом, який бачить людина в сітці. Після lane запис сам так нормалізує
-- (CellValueData.Normalized), а сервер і без цього кроку читає їх як «не заповнено» (CellValueData.IsEmptyOrBlank), тож
-- крок — прибирання старих даних, від нього не залежить коректність.
--
-- Порядок у вікні: після розгортання, будь-коли; повторний запуск — 0 рядків. Пише пакетами по @Batch (короткі блокування).
-- Без аудиту комірок навмисно: видиме значення не змінюється (порожнє лишається порожнім).
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Batch int = 5000;
DECLARE @Done int = 1;
DECLARE @Total int = 0;

SELECT COUNT(*) AS BlankCellsBefore
  FROM doc.CellValue
 WHERE IsEmpty = 0
   AND ValueString IS NOT NULL AND TRIM(NCHAR(9) + NCHAR(10) + NCHAR(13) + NCHAR(32) + NCHAR(160) FROM ValueString) = N''
   AND ValueNumeric IS NULL AND ValueDate IS NULL AND ValueBool IS NULL
   AND ValueRegistryEntryId IS NULL AND ValueUnitId IS NULL;

WHILE @Done > 0
BEGIN
    UPDATE TOP (@Batch) doc.CellValue
       SET ValueString = NULL, IsEmpty = 1
     WHERE IsEmpty = 0
       AND ValueString IS NOT NULL AND TRIM(NCHAR(9) + NCHAR(10) + NCHAR(13) + NCHAR(32) + NCHAR(160) FROM ValueString) = N''
       AND ValueNumeric IS NULL AND ValueDate IS NULL AND ValueBool IS NULL
       AND ValueRegistryEntryId IS NULL AND ValueUnitId IS NULL;
    SET @Done = @@ROWCOUNT;
    SET @Total += @Done;
END;

SELECT @Total AS BlankCellsNormalized;
