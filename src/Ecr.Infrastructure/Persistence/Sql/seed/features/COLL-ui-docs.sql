-- COLL:ui-docs ── ru/kz UI-19/UI-29/UI-18: перелік документів і швидкий перегляд; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'segments.approvedOf', N'ru', N'{done} из {total} утверждено'),
    (N'segments.approvedOf', N'kz', N'{total} ішінен {done} бекітілді'),
    (N'documents.document', N'ru', N'Документ'),
    (N'documents.document', N'kz', N'Құжат'),
    (N'documents.issues', N'ru', N'Замечания'),
    (N'documents.issues', N'kz', N'Ескертулер'),
    (N'documents.issuesHint', N'ru', N'Ошибок: {errors}, предупреждений: {warnings}'),
    (N'documents.issuesHint', N'kz', N'Қателер: {errors}, ескертулер: {warnings}'),
    (N'documents.issuesWithoutSource', N'ru', N'Какой-то период документа ещё не проверялся, либо документ-источник или результаты изменились после последней проверки, поэтому точное число может быть другим. После пересчёта документ обычно проверяется сам. Откройте документ, чтобы увидеть его замечания сейчас; чтобы обновить это число, нажмите в нём «Проверить» в этом периоде'),
    (N'documents.issuesWithoutSource', N'kz', N'Құжаттың бір кезеңі әлі тексерілмеген немесе соңғы тексеруден кейін дереккөз құжаты не нәтижелер өзгерген, сондықтан нақты сан басқа болуы мүмкін. Қайта есептеуден кейін құжат әдетте өзі тексеріледі. Қазіргі ескертулерін көру үшін құжатты ашыңыз; бұл санды жаңарту үшін құжаттағы сол кезеңде «Тексеру» түймесін басыңыз'),
    (N'documents.issuesNeedCheck', N'ru', N'нужна новая проверка'),
    (N'documents.issuesNeedCheck', N'kz', N'қайта тексеру керек'),
    (N'documents.issuesMoreInDocument', N'ru', N'в документе есть ещё'),
    (N'documents.issuesMoreInDocument', N'kz', N'құжатта тағы бар'),
    (N'documents.issuesMoreInDocumentHint', N'ru', N'Документ-источник изменился после утверждения: {months}. В документе это тоже замечание, а в число здесь оно не входит. Утверждённые периоды сами не пересчитываются: откройте документ и проверьте эти периоды'),
    (N'documents.issuesMoreInDocumentHint', N'kz', N'Дереккөз құжаты бекітілгеннен кейін өзгерді: {months}. Құжатта бұл да ескерту, ал мұндағы санға ол кірмейді. Бекітілген кезеңдер өздігінен қайта есептелмейді: құжатты ашып, осы кезеңдерді қарап шығыңыз'),
    (N'documents.summaryWithIssuesHint', N'ru', N'Документы, у которых число замечаний в списке больше нуля. Неточное число берётся таким, как показано, поэтому этот счётчик может измениться после новой проверки'),
    (N'documents.summaryWithIssuesHint', N'kz', N'Тізімдегі ескертулер саны нөлден көп құжаттар. Нақты емес сан көрсетілгендей алынады, сондықтан бұл есептегіш жаңа тексеруден кейін өзгеруі мүмкін'),
    (N'documents.issuesNotChecked', N'ru', N'Документ ещё не проверяли'),
    (N'documents.issuesNotChecked', N'kz', N'Құжат әлі тексерілмеген'),
    (N'documents.issuesHidden', N'ru', N'Часть документа вам не открыта, поэтому число не показано'),
    (N'documents.issuesHidden', N'kz', N'Құжаттың бір бөлігі сізге ашық емес, сондықтан сан көрсетілмейді'),
    (N'documents.updated', N'ru', N'Изменён'),
    (N'documents.updated', N'kz', N'Өзгертілді'),
    (N'documents.quickLookColumn', N'ru', N'Быстрый просмотр'),
    (N'documents.quickLookColumn', N'kz', N'Жылдам қарау'),
    (N'documents.quickLook', N'ru', N'Быстрый просмотр {key}'),
    (N'documents.quickLook', N'kz', N'{key} — жылдам қарау'),
    (N'documents.quickLookClose', N'ru', N'Закрыть быстрый просмотр'),
    (N'documents.quickLookClose', N'kz', N'Жылдам қарауды жабу'),
    (N'documents.openDocument', N'ru', N'Открыть документ'),
    (N'documents.openDocument', N'kz', N'Құжатты ашу'),
    (N'documents.quickLookResponsible', N'ru', N'Ответственные'),
    (N'documents.quickLookResponsible', N'kz', N'Жауаптылар'),
    (N'documents.lastChangedBy', N'ru', N'Последним изменил'),
    (N'documents.lastChangedBy', N'kz', N'Соңғы өзгерткен'),
    (N'documents.quickLookTablesFilled', N'ru', N'Заполнено таблиц: {filled} из {total}'),
    (N'documents.quickLookTablesFilled', N'kz', N'Толтырылған кестелер: {filled} / {total}'),
    (N'documents.quickLookLatestChanges', N'ru', N'Последние изменения'),
    (N'documents.quickLookLatestChanges', N'kz', N'Соңғы өзгерістер'),
    (N'documents.clearFilters', N'ru', N'Сбросить фильтры'),
    (N'documents.clearFilters', N'kz', N'Сүзгілерді тазалау')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:ui-docs ── кінець секції ──

-- COLL:ui-docs ── UI-19/UI-29/UI-18: колонки переліку документів, смужка аркушів, швидкий перегляд, Clear filters; ru/kz — порцією COLL:ui-docs у блоці I18N нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'segments.approvedOf', N'en', N'{done} of {total} approved', 1),
    (N'documents.document', N'en', N'Document', 1),
    (N'documents.issues', N'en', N'Issues', 1),
    (N'documents.issuesHint', N'en', N'Errors: {errors}, warnings: {warnings}', 1),
    (N'documents.issuesWithoutSource', N'en', N'A period of the document has not been checked yet, or its source document or results changed after the last check, so the exact number may be different. After a recalculation the document is usually checked again by itself. Open the document to see its issues as they are now; to update this number, press «Validate» there in that period', 1),
    (N'documents.issuesNeedCheck', N'en', N'new check needed', 1),
    (N'documents.issuesMoreInDocument', N'en', N'more in the document', 1),
    (N'documents.issuesMoreInDocumentHint', N'en', N'The source document changed after the approval of {months}. The document shows this as an issue too, and the number here leaves it out. Approved periods are not recalculated by themselves: open the document and review these periods', 1),
    (N'documents.summaryWithIssuesHint', N'en', N'Documents whose number of issues in the list is above zero. A number that is not exact is taken as it is shown, so this counter can change after a new check', 1),
    (N'documents.issuesNotChecked', N'en', N'This document has not been checked yet', 1),
    (N'documents.issuesHidden', N'en', N'Part of the document is not open to you, so the number is not shown', 1),
    (N'documents.updated', N'en', N'Updated', 1),
    (N'documents.quickLookColumn', N'en', N'Quick look', 1),
    (N'documents.quickLook', N'en', N'Quick look at {key}', 1),
    (N'documents.quickLookClose', N'en', N'Close quick look', 1),
    (N'documents.openDocument', N'en', N'Open document', 1),
    (N'documents.quickLookResponsible', N'en', N'Responsible', 1),
    (N'documents.lastChangedBy', N'en', N'Last changed by', 1),
    (N'documents.quickLookTablesFilled', N'en', N'{filled} of {total} tables filled', 1),
    (N'documents.quickLookLatestChanges', N'en', N'Latest changes', 1),
    (N'documents.clearFilters', N'en', N'Clear filters', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:ui-docs ── кінець секції ──
-- COLL:ui-docs ── fx-doc-list-year-issue-counts: the hint names errors and warnings; existing bases, only while the old text stands ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesHint', N'en', N'Open validation errors: {count}', N'Errors: {errors}, warnings: {warnings}'),
    (N'documents.issuesHint', N'ru', N'Открытых ошибок проверки: {count}', N'Ошибок: {errors}, предупреждений: {warnings}'),
    (N'documents.issuesHint', N'kz', N'Ашық тексеру қателері: {count}', N'Қателер: {errors}, ескертулер: {warnings}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- COLL:ui-docs ── кінець секції ──
