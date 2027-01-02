-- PERMITS:header-values ── ru/kz: the line under "Type" of a permit header field (how many permits have a value); own portion ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'permits.editor.header.values.flag', N'ru', N'Поле «Да / Нет» — это признак: правила могут использовать его по коду.'),
    (N'permits.editor.header.values.flag', N'kz', N'«Иә / Жоқ» өрісі — белгі: ережелер оны коды бойынша қолдана алады.'),
    (N'permits.editor.header.values.none', N'ru', N'Значений пока нет.'),
    (N'permits.editor.header.values.none', N'kz', N'Әзірге мәндер жоқ.'),
    (N'permits.editor.header.values.only', N'ru', N'Значение есть у единственного разрешения.'),
    (N'permits.editor.header.values.only', N'kz', N'Жалғыз рұқсатта мән бар.'),
    (N'permits.editor.header.values.one', N'ru', N'Значение есть у одного разрешения ({count} из {total}).'),
    (N'permits.editor.header.values.one', N'kz', N'{total} рұқсаттың {count} рұқсатында мән бар.'),
    (N'permits.editor.header.values.some', N'ru', N'Значение есть у разрешений: {count} из {total}.'),
    (N'permits.editor.header.values.some', N'kz', N'{total} рұқсаттың {count} рұқсатында мән бар.'),
    (N'permits.editor.header.values.all', N'ru', N'Значение есть у всех разрешений ({total}).'),
    (N'permits.editor.header.values.all', N'kz', N'Барлық {total} рұқсатта мән бар.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PERMITS:header-values ── end of the section ──
-- PERMITS:header-values ── en: same screen; ru/kz - the portion above ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'permits.editor.header.values.flag', N'en', N'A Yes / No field is a flag: rules can use it by its code.', 1),
    (N'permits.editor.header.values.none', N'en', N'No values yet.', 1),
    (N'permits.editor.header.values.only', N'en', N'The only permit has a value.', 1),
    (N'permits.editor.header.values.one', N'en', N'{count} of {total} permits has a value.', 1),
    (N'permits.editor.header.values.some', N'en', N'{count} of {total} {total|permit|permits} {count|has|have} a value.', 1),
    (N'permits.editor.header.values.all', N'en', N'All {total} {total|permit|permits} {total|has|have} a value.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PERMITS:header-values ── end of the section ──
