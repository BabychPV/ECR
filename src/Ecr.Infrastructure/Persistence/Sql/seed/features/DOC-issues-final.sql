-- DOC-issues-year-actions ── ru/kz: Issues — «Перейти на аркуш» для пункту іншого аркуша без власної дії (P-1204-ISSUES-FINAL) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.goToSheet', N'ru', N'Перейти на лист'),
    (N'inspector.issues.goToSheet', N'kz', N'Параққа өту')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-issues-year-actions ── кінець секції ──
-- DOC-issues-year-actions ── en: Issues — «Go to sheet» ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.goToSheet', N'en', N'Go to sheet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-issues-year-actions ── кінець секції ──
-- DOC-issues-dedup-gates ── ru/kz: Issues — ворота подання документа: свій вид, «чому», залежні комірки (P-1204-ISSUES-FINAL) ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'inspector.issues.kind.gate', N'ru', N'Блокировки подачи'),
    (N'inspector.issues.kind.gate', N'kz', N'Тапсыруды тоқтататындар'),
    (N'inspector.issues.why.gateSourceMonth', N'ru', N'Подача невозможна, пока не утверждён период документа-источника: откройте этот документ и утвердите период.'),
    (N'inspector.issues.why.gateSourceMonth', N'kz', N'Дереккөз құжатының кезеңі бекітілмейінше тапсыру мүмкін емес: сол құжатты ашып, кезеңді бекітіңіз.'),
    (N'inspector.issues.why.gateSourceProject', N'ru', N'В проекте нет документа-источника за этот год; подача невозможна, пока его не создадут.'),
    (N'inspector.issues.why.gateSourceProject', N'kz', N'Жобада осы жылға дереккөз құжаты жоқ; ол жасалмайынша тапсыру мүмкін емес.'),
    (N'inspector.issues.why.gateOrphans', N'ru', N'Строки потеряли ссылку на справочник; откройте листы, найдите их и исправьте или удалите, иначе лист не подать.'),
    (N'inspector.issues.why.gateOrphans', N'kz', N'Жолдар анықтамалыққа сілтемесін жоғалтты; парақтарды ашып, оларды түзетіңіз немесе жойыңыз, әйтпесе парақты тапсыру мүмкін емес.'),
    (N'inspector.issues.dependent', N'ru', N'+ ещё не обновлено зависимых ячеек: {count}'),
    (N'inspector.issues.dependent', N'kz', N'+ әлі жаңартылмаған тәуелді ұяшықтар: {count}')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC-issues-dedup-gates ── кінець секції ──
-- DOC-issues-dedup-gates ── en: Issues — ворота подання, залежні комірки ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'inspector.issues.kind.gate', N'en', N'Submission blockers', 1),
    (N'inspector.issues.why.gateSourceMonth', N'en', N'Submission is blocked until the source document period is approved: open the source document and approve it.', 1),
    (N'inspector.issues.why.gateSourceProject', N'en', N'The project has no source document for this year; submission is blocked until it is created.', 1),
    (N'inspector.issues.why.gateOrphans', N'en', N'Rows lost their registry reference; open the sheets, find them and fix or remove them, otherwise the sheet cannot be submitted.', 1),
    (N'inspector.issues.dependent', N'en', N'+ {count} dependent {count|cell|cells} not updated yet', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC-issues-dedup-gates ── кінець секції ──
