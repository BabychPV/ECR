-- FXLO:live-leftovers ── ru/kz: майстер «New document» — архівний шаблон (AC-1); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'documents.createTemplateArchivedTitle', N'ru', N'Этот шаблон больше не предлагается'),
    (N'documents.createTemplateArchivedTitle', N'kz', N'Бұл үлгі енді ұсынылмайды'),
    (N'documents.createTemplateArchivedText', N'ru', N'Шаблон в архиве: новые документы по нему больше не создаются. Выберите другой шаблон или обратитесь к администратору.'),
    (N'documents.createTemplateArchivedText', N'kz', N'Үлгі мұрағатта: ол бойынша жаңа құжаттар енді құрылмайды. Басқа үлгіні таңдаңыз немесе әкімшіге хабарласыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- FXLO:live-leftovers ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'documents.createTemplateArchivedTitle', N'en', N'This template is no longer offered', 1),
    (N'documents.createTemplateArchivedText', N'en', N'The template is archived: new documents are no longer created from it. Choose another template or contact an administrator.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO

-- FXLO:live-leftovers ── AC-4 (ms-only-editor): опис сторінки Methodologies — під скрипти, без «формул і констант» ──
-- Нове значення наявного ключа: старе (випущене) значення -> нове; епілог оновлює, лише поки в базі стоїть старе.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'nav.methodologies.description', N'en',
     N'How emissions are calculated: formulas, constants and the rules that bind them to table rows. A published version is what documents calculate with.',
     N'How emissions are calculated: a script for each methodology reads table columns and writes the results. A published version is what documents calculate with.'),
    (N'nav.methodologies.description', N'ru',
     N'Как рассчитываются выбросы: формулы, константы и правила, связывающие их со строками таблиц. Документы считаются по опубликованной версии.',
     N'Как рассчитываются выбросы: скрипт каждой методологии читает столбцы таблиц и записывает результаты. Документы считаются по опубликованной версии.'),
    (N'nav.methodologies.description', N'kz',
     N'Шығарындылар қалай есептеледі: формулалар, тұрақтылар және оларды кесте жолдарымен байланыстыратын ережелер. Құжаттар жарияланған нұсқа бойынша есептеледі.',
     N'Шығарындылар қалай есептеледі: әр әдістеменің скрипті кесте бағандарын оқып, нәтижелерді жазады. Құжаттар жарияланған нұсқа бойынша есептеледі.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- FXLO:live-leftovers ── кінець секції ──
