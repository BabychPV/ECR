-- COLL:d234 ── ru/kz ширини колонки (D-234); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-TMPL-0422.widthOutOfRange', N'ru', N'Ширина столбца должна быть целым числом от 40 до 800 px, получено "{widthPx}".'),
    (N'err.ECR-TMPL-0422.widthOutOfRange', N'kz', N'Баған ені 40-тан 800 px-ке дейінгі бүтін сан болуы керек, алынған мән "{widthPx}".'),
    (N'columns.width', N'ru', N'Ширина по умолчанию, px'),
    (N'columns.width', N'kz', N'Әдепкі ені, px'),
    (N'columns.widthHint', N'ru', N'От 40 до 800; пусто — типовая ширина для типа данных. Ширина, заданная пользователем в таблице, перекрывает эту.'),
    (N'columns.widthHint', N'kz', N'40-тан 800-ге дейін; бос — деректер түрінің әдепкі ені. Пайдаланушы кестеде орнатқан ені мұны басады.'),
    (N'columns.errWidth', N'ru', N'Ширина должна быть целым числом от 40 до 800.'),
    (N'columns.errWidth', N'kz', N'Ен 40-тан 800-ге дейінгі бүтін сан болуы керек.'),
    (N'grid.columnWidths.reset', N'ru', N'Сбросить ширину столбцов'),
    (N'grid.columnWidths.reset', N'kz', N'Баған енін қалпына келтіру')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:d234 ── кінець секції ──

-- COLL:d234 ── Ширина колонки (D-234): відмова 422 і підписи форми колонки / скидання ширин у сітці ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-TMPL-0422.widthOutOfRange', N'en', N'Column width must be a whole number from 40 to 800 px, got "{widthPx}".', 1),
    (N'columns.width',                     N'en', N'Default width, px', 1),
    (N'columns.widthHint',                 N'en', N'From 40 to 800; empty means the default for the data type. A width a user sets in the grid overrides it.', 1),
    (N'columns.errWidth',                  N'en', N'Width must be a whole number from 40 to 800.', 1),
    (N'grid.columnWidths.reset',           N'en', N'Reset column widths', 1)
    -- ru/kz — окремою порцією `COLL:d234` у блоці I18N нижче.
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:d234 ── кінець секції ──

-- COLL:f193-show-total ── ru/kz: the total under a column can be switched off ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'columns.showTotal', N'ru', N'Показывать итог'),
    (N'columns.showTotal', N'kz', N'Жиынын көрсету'),
    (N'columns.showTotalHint', N'ru', N'Сумма строк под столбцом. Выключите там, где сумма не имеет смысла: плотность, температура, проценты, коэффициенты. Числа в строках и расчёты не меняются.'),
    (N'columns.showTotalHint', N'kz', N'Баған астындағы жолдардың қосындысы. Қосындының мағынасы жоқ жерде өшіріңіз: тығыздық, температура, пайыздар, коэффициенттер. Жолдардағы сандар мен есептеулер өзгермейді.'),
    (N'columns.noTotal', N'ru', N'Без итога'),
    (N'columns.noTotal', N'kz', N'Жиынсыз'),
    (N'columns.bulkSaved', N'ru', N'Оформление обновлено у столбцов: {count} (ревизия {revision}).'),
    (N'columns.bulkSaved', N'kz', N'Безендіруі жаңартылған бағандар: {count} (ревизия {revision}).'),
    (N'grid.totalSwitchedOff', N'ru', N'Итог для этого столбца в шаблоне выключен.'),
    (N'grid.totalSwitchedOff', N'kz', N'Бұл баған үшін жиын үлгіде өшірілген.'),
    (N'err.ECR-TMPL-0409.showTotalWithdrawn', N'ru', N'Версия {version} выведена из использования, поэтому показ итога столбца в ней больше не меняется. Ничего не изменено. Измените его в опубликованной версии или создайте новую.'),
    (N'err.ECR-TMPL-0409.showTotalWithdrawn', N'kz', N'{version} нұсқасы қолданыстан шығарылған, сондықтан онда баған жиынын көрсетуді енді өзгертуге болмайды. Ештеңе өзгертілген жоқ. Оны жарияланған нұсқада өзгертіңіз немесе жаңа нұсқа жасаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- COLL:f193-show-total ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'columns.showTotal', N'en', N'Show total', 1),
    (N'columns.showTotalHint', N'en', N'The sum of the rows, shown under the column. Switch it off where a sum means nothing: density, temperature, percentages, factors. The numbers in the rows and the calculations stay the same.', 1),
    (N'columns.noTotal', N'en', N'No total', 1),
    (N'columns.bulkSaved', N'en', N'Appearance updated for {count} column(s) (revision {revision}).', 1),
    (N'grid.totalSwitchedOff', N'en', N'The template shows no total for this column.', 1),
    (N'err.ECR-TMPL-0409.showTotalWithdrawn', N'en', N'Version {version} is withdrawn, so the total of a column cannot be switched in it any more. Nothing was changed. Switch it in the published version, or create a new version.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:f193-show-total ── end of section ──
