-- PROJECTS-archive-move-failed ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'notifications.archiveTransfer.failedInUse.body', N'ru', N'Год {year} проектов {projects} не перенесён в архив: 30 минут подряд таблицы документов были заняты другой работой (отчёт, импорт, расчёт). Ничего не потеряно: документы и отчёты читают год как раньше. Следующий ночной перенос повторит попытку. Если он снова не удастся по той же причине, попросите администратора перенести долгую работу на другое время или запустить перенос, когда нагрузка меньше.'),
    (N'notifications.archiveTransfer.failedInUse.body', N'kz', N'{projects} жобаларының {year} жылы мұрағатқа көшірілмеді: 30 минут бойы құжаттар кестелерін басқа жұмыс (есеп, импорт, есептеу) пайдаланып жатты. Ештеңе жоғалған жоқ: құжаттар мен есептер жылды бұрынғыдай оқиды. Келесі түнгі көшіру әрекетті қайталайды. Сол себеппен қайта сәтсіз болса, әкімшіден ұзақ жұмысты басқа уақытқа ауыстыруды немесе жүктеме аз кезде көшіруді іске қосуды сұраңыз.'),
    (N'notifications.archiveTransfer.failedLostKey.body', N'ru', N'Год {year} проектов {projects} не перенесён в архив: в базе данных пропала проверка связи между таблицами, без которой перенос невозможен. Ничего не потеряно: документы и отчёты читают год как раньше. Попросите администратора базы данных вернуть проверку в нерабочее время командой EXEC arc.usp_RestoreArchiveConstraints; следующий ночной перенос повторит попытку.'),
    (N'notifications.archiveTransfer.failedLostKey.body', N'kz', N'{projects} жобаларының {year} жылы мұрағатқа көшірілмеді: деректер қорында көшіруге қажет кестелер арасындағы байланыс тексеруі жоғалған. Ештеңе жоғалған жоқ: құжаттар мен есептер жылды бұрынғыдай оқиды. Деректер қорының әкімшісінен тексеруді жұмыс уақытынан тыс EXEC arc.usp_RestoreArchiveConstraints командасымен қайтаруды сұраңыз; келесі түнгі көшіру әрекетті қайталайды.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS-archive-move-failed ── end of section ──
-- PROJECTS-archive-move-failed ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'notifications.archiveTransfer.failedInUse.body', N'en', N'The year {year} of projects {projects} was not moved to the archive: for 30 minutes the tables of the documents were in use by other work (a report, an import, a calculation). Nothing is lost: documents and reports read the year as before. The next nightly move tries again. If it fails again for the same reason, ask an administrator to move the long work to another hour or to start the move when less is going on.', 1),
    (N'notifications.archiveTransfer.failedLostKey.body', N'en', N'The year {year} of projects {projects} was not moved to the archive: the database has lost a check between its tables that the move needs. Nothing is lost: documents and reports read the year as before. Ask the database administrator to restore the check outside working hours with EXEC arc.usp_RestoreArchiveConstraints; the next nightly move then tries again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PROJECTS-archive-move-failed ── end of section ──
