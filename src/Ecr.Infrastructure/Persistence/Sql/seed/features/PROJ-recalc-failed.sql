-- PROJ-recalc-failed ── ru/kz integ-recalc-self-heal: documents a failed job of the project left without a recalculation ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.recalcFailed.title', N'ru', N'Документы, не поставленные на пересчёт: {count}'),
    (N'projects.recalcFailed.title', N'kz', N'Қайта есептеуге қойылмаған құжаттар: {count}'),
    (N'projects.recalcFailed.what', N'ru', N'После открытия периодов или переноса на новую версию шаблона система не смогла поставить их на пересчёт, последняя попытка {at}: {reason}. Числа этих документов могут быть старыми.'),
    (N'projects.recalcFailed.what', N'kz', N'Кезеңдер ашылғаннан немесе үлгінің жаңа нұсқасына көшірілгеннен кейін жүйе оларды қайта есептеуге қоя алмады, соңғы әрекет {at}: {reason}. Бұл құжаттардың сандары ескі болуы мүмкін.'),
    (N'projects.recalcFailed.next', N'ru', N'Откройте вкладку с периодами и нажмите «Пересчитать проект…». Если такой кнопки нет или сообщение не исчезает, сообщите администратору.'),
    (N'projects.recalcFailed.next', N'kz', N'Кезеңдер қойындысын ашып, «Жобаны қайта есептеу…» батырмасын басыңыз. Ондай батырма болмаса немесе хабар жоғалмаса, әкімшіге хабарлаңыз.'),
    (N'projects.recalcUnknown.title', N'ru', N'Неизвестно, ждут ли документы пересчёта'),
    (N'projects.recalcUnknown.title', N'kz', N'Құжаттардың қайта есептеуді күтіп тұрғаны белгісіз'),
    (N'projects.recalcUnknown.what', N'ru', N'Не удалось прочитать состояние пересчёта этого проекта. Некоторые документы могут ещё ждать пересчёта, и их числа могут быть старыми.'),
    (N'projects.recalcUnknown.what', N'kz', N'Осы жобаның қайта есептелу күйін оқу мүмкін болмады. Кейбір құжаттар қайта есептеуді әлі күтіп тұруы, ал олардың сандары ескі болуы мүмкін.'),
    (N'projects.recalcUnknown.next', N'ru', N'Повторите попытку или обновите страницу. Если сообщение не исчезает, сообщите администратору: в списке задач видно, какие пересчёты не выполнились.'),
    (N'projects.recalcUnknown.next', N'kz', N'Әрекетті қайталаңыз немесе бетті жаңартыңыз. Хабар жоғалмаса, әкімшіге хабарлаңыз: тапсырмалар тізімінде қай қайта есептеулер орындалмағаны көрінеді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJ-recalc-failed ── end of section ──
-- PROJ-recalc-failed ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.recalcFailed.title', N'en', N'Documents not queued for recalculation: {count}', 1),
    (N'projects.recalcFailed.what', N'en', N'After periods were opened or documents moved to a new template version, the system could not queue them for recalculation; last attempt {at}: {reason}. The numbers of these documents may be old.', 1),
    (N'projects.recalcFailed.next', N'en', N'Open the tab with the periods and press "Recalculate project…". If there is no such button, or this message stays, tell the administrator.', 1),
    (N'projects.recalcUnknown.title', N'en', N'It is not known whether documents wait for recalculation', 1),
    (N'projects.recalcUnknown.what', N'en', N'The state of the recalculation of this project could not be read. Some documents may still wait for it, and their numbers may be old.', 1),
    (N'projects.recalcUnknown.next', N'en', N'Try again or reload the page. If this message stays, tell the administrator: the list of jobs shows which recalculations failed.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PROJ-recalc-failed ── end of section ──
