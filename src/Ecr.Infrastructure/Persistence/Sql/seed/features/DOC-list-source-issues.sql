-- DOC:list-source-issues -- doc-list-source-issue-kinds: changed hint of the number of issues in the document list (key of COLL-ui-docs.sql) --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.issuesWithoutSource', N'en',
     N'Without the notes about the source document; open the document to see them',
     N'The source document or the results changed after the last check, so there may be more issues. Open the document to see them all; checking it updates this number'),
    (N'documents.issuesWithoutSource', N'ru',
     N'Без замечаний о документе-источнике; откройте документ, чтобы их увидеть',
     N'Документ-источник или результаты изменились после последней проверки, поэтому замечаний может быть больше. Откройте документ, чтобы увидеть все; проверка документа обновит это число'),
    (N'documents.issuesWithoutSource', N'kz',
     N'Дереккөз құжаты туралы ескертпелерсіз; оларды көру үшін құжатты ашыңыз',
     N'Соңғы тексеруден кейін дереккөз құжаты немесе нәтижелер өзгерді, сондықтан ескертпелер көбірек болуы мүмкін. Барлығын көру үшін құжатты ашыңыз; құжатты тексеру бұл санды жаңартады')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
