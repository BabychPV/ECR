-- REG:paste-part ── ru/kz: a paste into a registry whose search read only a part of the entries ──
-- kz is a working translation, to be checked by the terminologist.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'registries.data.cutPaste', N'ru', N'Вставленных ячеек оставлено без изменений: {count}. Записей с таким текстом (например, «{text}») слишком много, и просмотрены не все, поэтому нужная запись может существовать. {part} Вставьте полный код записи (или её полное название, если вставлена только его часть) либо выберите запись в самой ячейке.'),
    (N'registries.data.cutPaste', N'kz', N'Қойылған {count} ұяшық өзгертілмеді. Мұндай мәтіні бар жазбалар (мысалы, «{text}») тым көп, олардың бәрі қаралған жоқ, сондықтан қажетті жазба бар болуы мүмкін. {part} Жазбаның толық кодын (немесе атауының бір бөлігі ғана қойылған болса, толық атауын) қойыңыз не жазбаны ұяшықтың өзінде таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- REG:paste-part ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'registries.data.cutPaste', N'en', N'{count} pasted {count|cell|cells} {count|was|were} left unchanged. Too many entries contain this text (for example, "{text}") and not all of them were checked, so the entry may exist. {part} Paste the full code of the entry (or its full name, if only a part of it was pasted), or choose the entry in the cell itself.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
