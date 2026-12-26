# Чи не замінило джерело введених чисел після перенесення на річний шаблон, 12.2026

**Кому це потрібно.** Тому, хто встановлює пачку 21, якщо документи вже переносили з місячного шаблону (копія аркуша на кожен місяць) на річний (місяці в
колонках). Після такого перенесення система не завжди знає, що число ввела людина, тож наступне завантаження могло замінити його числом джерела. Пачка 21 про це
попереджає під час нових перенесень, але вже замінених чисел не повертає. Цей запит показує їх.

**Запит нічого не змінює.** Він лише читає базу й складає проміжні списки у власних змінних, які зникають разом із ним.

**Як запустити.** SQL Server 2016 або новіший, у базі ECR. Впишіть номер документа в рядок `@DocumentId` і виконайте весь текст за один раз. Один запуск - один
документ. Малий документ - до секунди, з кількома мільйонами записів журналу - близько десяти, тому беріть час, коли людей небагато.

**Що означає відповідь.**

| Перша таблиця | Що це |
|---|---|
| `MoveFound` = 0 | такого перенесення для цього документа не знайдено; перевірка його не стосується. Це не означає «нічого не втрачено» |
| `MoveFound` = 1 | знайдено останнє таке перенесення, `MovedAtUtc` - коли (час UTC) |

| Друга таблиця | Що це |
|---|---|
| порожня, а `MoveFound` = 1 | серед того, що запит бачить, замінених чисел немає |
| є рядки | до перенесення останнім у комірці було число людини (`TypedNumber`), а тепер там число джерела (`PresentNumber`). Не більше 200 рядків: якщо їх рівно 200, може бути ще |

**Рядок не означає помилки.** Можливо, число джерела й потрібне. Покажіть перелік людині, яка веде документ. Якщо має бути введене число, введіть його в комірку
знову; поданий або затверджений місяць спершу поверніть у роботу.

**Чого запит не бачить:** попередніх перенесень такого виду, якщо їх було кілька; значень, що не є числами; числа, введеного під кодом, якого немає ні в старої, ні в
нової колонки; колонки, перейменованої ще раз після перенесення; того, що перенесення поклало в рядок іншого місяця; видалених рядків; числа джерела, рівного
введеному; комірок, які людина змінила після перенесення.

```sql
-- READ-ONLY. Cells of ONE document where a person's number was the last word before the move to the year layout, and a number of a source stands now.
-- Set @DocumentId and run the whole batch. It writes only to its own table variables; at most 200 rows. SQL Server 2016 or later.
-- If the first result says 0, there is no such move for this document. More than 200 rows found: the list is cut.
-- It does not see: moves before the last one of that kind; values that are not numbers; a number typed under a code that neither the old nor the new
-- column has; what the move put into another month's row; deleted rows; a number of the source equal to the typed one; cells a person changed after the move.
SET NOCOUNT ON;
DECLARE @DocumentId bigint = 0;   -- <- the document

DECLARE @ProjectId int, @TemplateId int, @MovedAt datetime2(3), @FromId int, @ToId int, @Details nvarchar(max);
SELECT @ProjectId = d.ProjectId, @TemplateId = COALESCE(d.TemplateId, v.TemplateId)
  FROM doc.Document AS d
  JOIN doc.Project AS p ON p.Id = d.ProjectId
  LEFT JOIN cfg.TemplateVersion AS v ON v.Id = p.TemplateVersionId
 WHERE d.Id = @DocumentId;

-- The last finished move of the project from "a copy per month" (Layout 0) to "a year with months in columns" (Layout 1).
SELECT TOP (1) @MovedAt = m.ChangedAt, @FromId = m.FromId, @ToId = m.ToId, @Details = m.DetailsJson
  FROM (SELECT e.ChangedAt, e.Id, e.DetailsJson,
               TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.projectId')) AS ProjectId,
               TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.fromVersionId')) AS FromId,
               TRY_CONVERT(int, JSON_VALUE(e.DetailsJson, '$.toVersionId')) AS ToId
          FROM aud.SecurityEvent AS e
         WHERE e.EventType = N'DocumentVersionMigrated' AND ISJSON(e.DetailsJson) = 1) AS m
  JOIN cfg.TemplateVersion AS f ON f.Id = m.FromId AND f.Layout = 0
  JOIN cfg.TemplateVersion AS t ON t.Id = m.ToId AND t.Layout = 1 AND t.TemplateId = @TemplateId
 WHERE m.ProjectId = @ProjectId
 ORDER BY m.ChangedAt DESC, m.Id DESC;

SELECT CASE WHEN @MovedAt IS NULL THEN 0 ELSE 1 END AS MoveFound, @MovedAt AS MovedAtUtc;

-- Columns of the template under their codes, in all its versions.
DECLARE @col TABLE (Id int NOT NULL PRIMARY KEY, VersionId int NOT NULL, SheetCode nvarchar(128) NOT NULL, TableCode nvarchar(128) NOT NULL,
                    ColumnCode nvarchar(128) NOT NULL, MonthNumber int NULL, INDEX IX_path (SheetCode, TableCode, ColumnCode));
INSERT INTO @col (Id, VersionId, SheetCode, TableCode, ColumnCode, MonthNumber)
SELECT c.Id, v.Id, s.Code, t.Code, c.Code, CASE WHEN c.IsMonthColumn = 1 THEN c.MonthNumber END
  FROM cfg.TemplateVersion AS v
  JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id
  JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id
  JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id
 WHERE v.TemplateId = @TemplateId AND @MovedAt IS NOT NULL;

-- Where the move put a column: into a column for each month, under a new code, or under the same one. M: only in this month.
DECLARE @pair TABLE (OldId int NOT NULL, M int NOT NULL, NewId int NOT NULL, PRIMARY KEY (OldId, M, NewId));
INSERT INTO @pair (OldId, M, NewId)
SELECT DISTINCT j.o, j.m, j.n
  FROM OPENJSON(CASE WHEN ISJSON(@Details) = 1 THEN @Details ELSE N'{}' END, '$.monthColumns') WITH (o int '$.o', m int '$.m', n int '$.n') AS j
 WHERE j.o IS NOT NULL AND j.m BETWEEN 1 AND 12 AND j.n IS NOT NULL;
INSERT INTO @pair (OldId, M, NewId)
SELECT DISTINCT f.Id, 0, t.Id
  FROM cfg.ColumnRenameProject AS r
  JOIN @col AS f ON f.Id = r.FromColumnDefId AND f.VersionId = @FromId
  JOIN @col AS t ON t.Id = r.ToColumnDefId AND t.VersionId = @ToId
 WHERE r.ProjectId = @ProjectId AND NOT EXISTS (SELECT 1 FROM @pair AS p WHERE p.OldId = f.Id);
INSERT INTO @pair (OldId, M, NewId)
SELECT f.Id, 0, t.Id
  FROM @col AS f
  JOIN @col AS t ON t.VersionId = @ToId AND t.SheetCode = f.SheetCode AND t.TableCode = f.TableCode AND t.ColumnCode = f.ColumnCode
 WHERE f.VersionId = @FromId AND NOT EXISTS (SELECT 1 FROM @pair AS p WHERE p.OldId = f.Id OR p.NewId = t.Id);

-- Every id an entry of the cell may name: the old and the new column under their codes in any version. A cell is a row and a NewId.
DECLARE @name TABLE (EntryId int NOT NULL, M int NOT NULL, NewId int NOT NULL, PRIMARY KEY (EntryId, M, NewId));
INSERT INTO @name (EntryId, M, NewId)
SELECT DISTINCT e.Id, p.M, p.NewId
  FROM @pair AS p
  JOIN @col AS k ON k.Id IN (p.OldId, p.NewId)
  JOIN @col AS e ON e.SheetCode = k.SheetCode AND e.TableCode = k.TableCode AND e.ColumnCode = k.ColumnCode;

-- The journal of the document from its two indexes, joined on Id, without looking up the entries: what people wrote before the move, the cells of
-- these entries, and then only what was written into these cells later. An entry with a higher Id is later. The entries of a calculation are left out.
DECLARE @typed TABLE (Id bigint NOT NULL PRIMARY KEY, M int NOT NULL);
INSERT INTO @typed (Id, M)
SELECT w.Id, w.PeriodKey % 100
  FROM aud.CellChange AS w WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId)))
 WHERE w.DocumentId = @DocumentId AND w.ChangedAt < @MovedAt
   AND w.Origin IN (N'UserEdit', N'Import', N'ImportOverwrite', N'ApproverEdit', N'FormulaOverride', N'FormulaRestored', N'SourceOverride',
                    N'SourceRestored')
OPTION (RECOMPILE);

DECLARE @wanted TABLE (RowId bigint NOT NULL, NewId int NOT NULL, M int NOT NULL, TypedId bigint NOT NULL, PRIMARY KEY (RowId, NewId));
INSERT INTO @wanted (RowId, NewId, M, TypedId)
SELECT c.TableRowId, n.NewId, MAX(t.M), MAX(t.Id)
  FROM @typed AS t
 INNER HASH JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId))) ON c.Id = t.Id
  JOIN @name AS n ON n.EntryId = c.ColumnDefId AND (n.M = 0 OR n.M = t.M)
 WHERE c.DocumentId = @DocumentId
 GROUP BY c.TableRowId, n.NewId
OPTION (RECOMPILE);

DECLARE @entry TABLE (Id bigint NOT NULL, RowId bigint NOT NULL, NewId int NOT NULL, PRIMARY KEY (Id, NewId));
INSERT INTO @entry (Id, RowId, NewId)
SELECT c.Id, c.TableRowId, n.NewId
  FROM @wanted AS k
 INNER HASH JOIN @name AS n ON n.NewId = k.NewId AND (n.M = 0 OR n.M = k.M)
 INNER HASH JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId)))
    ON c.TableRowId = k.RowId AND c.ColumnDefId = n.EntryId AND c.Id > k.TypedId
 WHERE c.DocumentId = @DocumentId
OPTION (RECOMPILE);

-- Only the source wrote after the person, and never before the move: the number of the person was the last word then.
DECLARE @cell TABLE (RowId bigint NOT NULL, NewId int NOT NULL, PeriodKey int NOT NULL, SourceId bigint NOT NULL, PRIMARY KEY (RowId, NewId));
INSERT INTO @cell (RowId, NewId, PeriodKey, SourceId)
SELECT e.RowId, e.NewId, MAX(w.PeriodKey), MAX(w.Id)
  FROM @entry AS e
 INNER HASH JOIN aud.CellChange AS w WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId))) ON w.Id = e.Id
 WHERE w.DocumentId = @DocumentId
   AND w.Origin IN (N'Integration', N'UserEdit', N'Import', N'ImportOverwrite', N'ApproverEdit', N'FormulaOverride', N'FormulaRestored',
                    N'SourceOverride', N'SourceRestored')
 GROUP BY e.RowId, e.NewId
HAVING MIN(w.ChangedAt) >= @MovedAt AND MAX(CASE WHEN w.Origin <> N'Integration' THEN 1 ELSE 0 END) = 0
OPTION (RECOMPILE);

SELECT TOP (200)
       nc.SheetCode AS Sheet, nc.TableCode AS [Table], r.RowKey AS [Row], nc.ColumnCode AS [Column], k.PeriodKey AS [Month],
       typed.NewValue AS TypedNumber, typed.ChangedAt AS TypedAtUtc, v.ValueNumeric AS PresentNumber, src.ChangedAt AS SourceWroteAtUtc
  FROM @cell AS k
 INNER LOOP JOIN @wanted AS h ON h.RowId = k.RowId AND h.NewId = k.NewId
 INNER LOOP JOIN @col AS nc ON nc.Id = k.NewId
 INNER LOOP JOIN doc.TableRow AS r ON r.PeriodKey = k.PeriodKey AND r.Id = k.RowId AND r.IsDeleted = 0
 CROSS APPLY (SELECT TOP (1) c.ChangedAt, j.NewValue, j.Origin
                FROM @name AS n
               INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId)))
                  ON c.DocumentId = @DocumentId AND c.TableRowId = k.RowId AND c.ColumnDefId = n.EntryId AND c.Id = h.TypedId
               INNER LOOP JOIN aud.CellChange AS j ON j.ChangedAt = c.ChangedAt AND j.Id = c.Id
               WHERE n.NewId = k.NewId) AS typed
 CROSS APPLY (SELECT TOP (1) c.ChangedAt, j.NewValue
                FROM @name AS n
               INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId)))
                  ON c.DocumentId = @DocumentId AND c.TableRowId = k.RowId AND c.ColumnDefId = n.EntryId AND c.Id = k.SourceId
               INNER LOOP JOIN aud.CellChange AS j ON j.ChangedAt = c.ChangedAt AND j.Id = c.Id
               WHERE n.NewId = k.NewId) AS src
 CROSS APPLY (SELECT TOP (1) cv.ValueNumeric
                FROM @col AS now
               INNER LOOP JOIN doc.CellValue AS cv ON cv.PeriodKey = k.PeriodKey AND cv.TableRowId = k.RowId AND cv.ColumnDefId = now.Id
               WHERE now.SheetCode = nc.SheetCode AND now.TableCode = nc.TableCode AND now.ColumnCode = nc.ColumnCode
                 AND cv.IsEmpty = 0 AND cv.IsCalculated = 0 AND cv.ValueNumeric IS NOT NULL
               ORDER BY now.Id DESC) AS v
 WHERE typed.Origin NOT IN (N'SourceRestored', N'FormulaRestored')    -- there the person gave the cell back
   AND DATALENGTH(typed.NewValue) > 0 AND DATALENGTH(src.NewValue) > 0
   AND (TRY_CONVERT(decimal(34, 16), typed.NewValue) IS NULL OR TRY_CONVERT(decimal(34, 16), typed.NewValue) <> v.ValueNumeric)
 ORDER BY k.RowId, k.NewId    -- the order of the key: the reading stops at 200
OPTION (RECOMPILE);
```
