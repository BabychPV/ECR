-- F5:shared-job -- submit and approve refused while a job of many documents has not queued this document yet (`SourceCascadePendingCheck`).
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-SUB-4221.projectRecalculationPending',  N'en', N'The sheet cannot be submitted or approved yet: the whole project is being recalculated, and the turn of this document has not come yet. Asked for {minutes} min ago; jobs before it in the queue: {ahead}; done: {percent} %. After that the document has its own recalculation, which is shown on its page. You do not have to do anything; repeat the action when it has finished.', 1),
    (N'err.ECR-SUB-4221.registryRecalculationPending', N'en', N'The sheet cannot be submitted or approved yet: a registry this document uses was changed, and the turn of this document to be recalculated has not come yet. Asked for {minutes} min ago; jobs before it in the queue: {ahead}; done: {percent} %. After that the document has its own recalculation, which is shown on its page. You do not have to do anything; repeat the action when it has finished.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-SUB-4221.projectRecalculationPending',  N'ru', N'Лист пока нельзя подать или утвердить: идёт пересчёт всего проекта, и до этого документа очередь ещё не дошла. Запрошен {minutes} мин назад; задач перед ним в очереди: {ahead}; выполнено: {percent} %. После этого у документа будет свой пересчёт, он виден на его странице. Ничего делать не нужно; повторите действие, когда он закончится.'),
    (N'err.ECR-SUB-4221.projectRecalculationPending',  N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: бүкіл жоба қайта есептелуде, бұл құжатқа кезек әлі жеткен жоқ. {minutes} минут бұрын сұралған; кезекте оның алдындағы тапсырмалар: {ahead}; орындалғаны: {percent} %. Содан кейін құжаттың өз қайта есептеуі болады, ол құжат бетінде көрінеді. Ештеңе істеудің қажеті жоқ; ол аяқталғанда әрекетті қайталаңыз.'),
    (N'err.ECR-SUB-4221.registryRecalculationPending', N'ru', N'Лист пока нельзя подать или утвердить: изменён справочник, который использует этот документ, и до пересчёта этого документа очередь ещё не дошла. Запрошен {minutes} мин назад; задач перед ним в очереди: {ahead}; выполнено: {percent} %. После этого у документа будет свой пересчёт, он виден на его странице. Ничего делать не нужно; повторите действие, когда он закончится.'),
    (N'err.ECR-SUB-4221.registryRecalculationPending', N'kz', N'Парақты әзірге тапсыруға немесе бекітуге болмайды: бұл құжат пайдаланатын анықтамалық өзгертілді, оны қайта есептеуге кезек әлі жеткен жоқ. {minutes} минут бұрын сұралған; кезекте оның алдындағы тапсырмалар: {ahead}; орындалғаны: {percent} %. Содан кейін құжаттың өз қайта есептеуі болады, ол құжат бетінде көрінеді. Ештеңе істеудің қажеті жоқ; ол аяқталғанда әрекетті қайталаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
