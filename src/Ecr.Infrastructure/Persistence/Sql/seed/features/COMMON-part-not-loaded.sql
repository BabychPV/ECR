-- A part of a form was not loaded from the server: said in its place, the rest of the form stays (shared/ui/lazyPart.tsx).
-- ⚠ kz: a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'common.partNotLoaded', N'ru', N'Эта часть страницы не загрузилась. Всё введённое на месте. Проверьте соединение и попробуйте ещё раз. Если не поможет, сохраните введённое и перезагрузите страницу.'),
    (N'common.partNotLoaded', N'kz', N'Беттің бұл бөлігі жүктелмеді. Енгізгеніңіз орнында. Байланысты тексеріп, қайталап көріңіз. Көмектеспесе, енгізгеніңізді сақтап, бетті қайта жүктеңіз.'),
    (N'common.partNotLoadedShort', N'ru', N'Не загрузилось. Ещё раз'),
    (N'common.partNotLoadedShort', N'kz', N'Жүктелмеді. Қайталау'),
    (N'common.partTryAgain', N'ru', N'Попробовать ещё раз'),
    (N'common.partTryAgain', N'kz', N'Қайталап көру'),
    (N'common.reloadPage', N'ru', N'Перезагрузить страницу'),
    (N'common.reloadPage', N'kz', N'Бетті қайта жүктеу')
       ) AS v ([Key], Lang, Val)
 OPTION (RECOMPILE);
GO

INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'common.partNotLoaded', N'en', N'This part of the page was not loaded. What you typed is still here. Check the connection and try again. If that does not help, save what you typed and reload the page.', 1),
    (N'common.partNotLoadedShort', N'en', N'Not loaded. Try again', 1),
    (N'common.partTryAgain', N'en', N'Try again', 1),
    (N'common.reloadPage', N'en', N'Reload the page', 1)
       ) AS v ([Key], Lang, Val, Scope)
 OPTION (RECOMPILE);
GO
