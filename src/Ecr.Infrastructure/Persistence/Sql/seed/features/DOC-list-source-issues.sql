-- DOC:list-source-issues -- doc-list-source-issue-kinds: changed hint of the number of issues in the document list (key of COLL-ui-docs.sql) --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesWithoutSource', N'en',
     N'Without the notes about the source document; open the document to see them',
     N'A period of the document has not been checked yet, or its source document or results changed after the last check, so the exact number may be different. After a recalculation the document is usually checked again by itself. Open the document to see its issues as they are now; to update this number, press «Validate» there in that period'),
    (N'documents.issuesWithoutSource', N'ru',
     N'Без замечаний о документе-источнике; откройте документ, чтобы их увидеть',
     N'Какой-то период документа ещё не проверялся, либо документ-источник или результаты изменились после последней проверки, поэтому точное число может быть другим. После пересчёта документ обычно проверяется сам. Откройте документ, чтобы увидеть его замечания сейчас; чтобы обновить это число, нажмите в нём «Проверить» в этом периоде'),
    (N'documents.issuesWithoutSource', N'kz',
     N'Дереккөз құжаты туралы ескертпелерсіз; оларды көру үшін құжатты ашыңыз',
     N'Құжаттың бір кезеңі әлі тексерілмеген немесе соңғы тексеруден кейін дереккөз құжаты не нәтижелер өзгерген, сондықтан нақты сан басқа болуы мүмкін. Қайта есептеуден кейін құжат әдетте өзі тексеріледі. Қазіргі ескертулерін көру үшін құжатты ашыңыз; бұл санды жаңарту үшін құжаттағы сол кезеңде «Тексеру» түймесін басыңыз')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOC:list-source-issues -- F85: a number that is not exact says so in words; the hint names the reason and the button.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesWithoutSource', N'en',
     N'The source document or the results changed after the last check, so there may be more issues. Open the document to see them all; checking it updates this number',
     N'A period of the document has not been checked yet, or its source document or results changed after the last check, so the exact number may be different. After a recalculation the document is usually checked again by itself. Open the document to see its issues as they are now; to update this number, press «Validate» there in that period'),
    (N'documents.issuesWithoutSource', N'ru',
     N'Документ-источник или результаты изменились после последней проверки, поэтому замечаний может быть больше. Откройте документ, чтобы увидеть все; проверка документа обновит это число',
     N'Какой-то период документа ещё не проверялся, либо документ-источник или результаты изменились после последней проверки, поэтому точное число может быть другим. После пересчёта документ обычно проверяется сам. Откройте документ, чтобы увидеть его замечания сейчас; чтобы обновить это число, нажмите в нём «Проверить» в этом периоде'),
    (N'documents.issuesWithoutSource', N'kz',
     N'Соңғы тексеруден кейін дереккөз құжаты немесе нәтижелер өзгерді, сондықтан ескертпелер көбірек болуы мүмкін. Барлығын көру үшін құжатты ашыңыз; құжатты тексеру бұл санды жаңартады',
     N'Құжаттың бір кезеңі әлі тексерілмеген немесе соңғы тексеруден кейін дереккөз құжаты не нәтижелер өзгерген, сондықтан нақты сан басқа болуы мүмкін. Қайта есептеуден кейін құжат әдетте өзі тексеріледі. Қазіргі ескертулерін көру үшін құжатты ашыңыз; бұл санды жаңарту үшін құжаттағы сол кезеңде «Тексеру» түймесін басыңыз')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOC:list-source-issues -- F107: a month that was never checked has no last check; the hint names both causes.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesWithoutSource', N'en',
     N'The source document or the results changed after the last check, so the exact number may be different. After a recalculation the document is usually checked again by itself. Open the document to see its issues as they are now; to update this number, press «Validate» there in the changed month',
     N'A period of the document has not been checked yet, or its source document or results changed after the last check, so the exact number may be different. After a recalculation the document is usually checked again by itself. Open the document to see its issues as they are now; to update this number, press «Validate» there in that period'),
    (N'documents.issuesWithoutSource', N'ru',
     N'Документ-источник или результаты изменились после последней проверки, поэтому точное число может быть другим. После пересчёта документ обычно проверяется сам. Откройте документ, чтобы увидеть его замечания сейчас; чтобы обновить это число, нажмите в нём «Проверить» в изменившемся месяце',
     N'Какой-то период документа ещё не проверялся, либо документ-источник или результаты изменились после последней проверки, поэтому точное число может быть другим. После пересчёта документ обычно проверяется сам. Откройте документ, чтобы увидеть его замечания сейчас; чтобы обновить это число, нажмите в нём «Проверить» в этом периоде'),
    (N'documents.issuesWithoutSource', N'kz',
     N'Соңғы тексеруден кейін дереккөз құжаты немесе нәтижелер өзгерді, сондықтан нақты сан басқа болуы мүмкін. Қайта есептеуден кейін құжат әдетте өзі тексеріледі. Қазіргі ескертулерін көру үшін құжатты ашыңыз; бұл санды жаңарту үшін құжаттағы өзгерген айда «Тексеру» түймесін басыңыз',
     N'Құжаттың бір кезеңі әлі тексерілмеген немесе соңғы тексеруден кейін дереккөз құжаты не нәтижелер өзгерген, сондықтан нақты сан басқа болуы мүмкін. Қайта есептеуден кейін құжат әдетте өзі тексеріледі. Қазіргі ескертулерін көру үшін құжатты ашыңыз; бұл санды жаңарту үшін құжаттағы сол кезеңде «Тексеру» түймесін басыңыз')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
