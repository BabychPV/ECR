-- DOC:delete-refusal-texts ── ru/kz: refusals to delete a document or a copy of a sheet, and the list of the edits that are lost ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.deleteClosedPeriodHidden', N'ru', N'Документ нельзя удалить: в нём есть данные закрытого периода, к которому у вас нет доступа. Обратитесь к администратору проекта.'),
    (N'err.ECR-DOC-0409.deleteClosedPeriodHidden', N'kz', N'Құжатты жоюға болмайды: онда сізге қолжетімсіз жабық кезеңнің деректері бар. Жоба әкімшісіне хабарласыңыз.'),
    (N'err.ECR-DOC-0409.sheetCopyHasWorkflowHidden', N'ru', N'Копию нельзя удалить: она подана или согласована в периоде, к которому у вас нет доступа. Обратитесь к администратору проекта.'),
    (N'err.ECR-DOC-0409.sheetCopyHasWorkflowHidden', N'kz', N'Көшірмені жоюға болмайды: ол сізге қолжетімсіз кезеңде ұсынылған немесе бекітілген. Жоба әкімшісіне хабарласыңыз.'),
    (N'documents.deleteLostHidden', N'ru', N'И ещё {count} в периодах или на листах, к которым у вас нет доступа. Они тоже будут потеряны.'),
    (N'documents.deleteLostHidden', N'kz', N'Және сізге қолжетімсіз кезеңдерде немесе парақтарда тағы {count}. Олар да жоғалады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- DOC:delete-refusal-texts ── end of the section ──
-- DOC:delete-refusal-texts ── en: the same texts ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.deleteClosedPeriodHidden', N'en', N'The document cannot be deleted: it has data in a closed period you have no access to. Ask the project administrator.', 1),
    (N'err.ECR-DOC-0409.sheetCopyHasWorkflowHidden', N'en', N'The copy cannot be deleted: it is submitted or approved in a period you have no access to. Ask the project administrator.', 1),
    (N'documents.deleteLostHidden', N'en', N'And {count} more in periods or sheets you have no access to. They are lost as well.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- DOC:delete-refusal-texts ── end of the section ──
