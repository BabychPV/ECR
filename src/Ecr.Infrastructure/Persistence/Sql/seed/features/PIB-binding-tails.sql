-- PIB:binding-tails ── ru/kz: D-603 хвости — діапазон «Даних з PI» з адреси (from/to), з яким сторінку відкриває «Звідки це значення» ──
-- ⚠ Окремий файл, а не PIB-binding-modal.sql: паралельні кроки D-603 дописують туди — без конфлікту злиття.
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piData.rangeCustom', N'ru', N'Диапазон {from} – {to}'),
    (N'piData.rangeCustom', N'kz', N'Аралық {from} – {to}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-tails ── кінець секції ──
-- PIB:binding-tails ── en: D-603 хвости; ru/kz — порцією вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piData.rangeCustom', N'en', N'Range {from} – {to}', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-tails ── кінець секції ──
