-- PROJECTS:unarchive-ui ── ✎ project-window (етап 7, порція 2, P8b, §10.5): вкладка Lifecycle — «Повернути з архіву», діалог і позначка нічного повернення ──
-- Тексти відмов сервера (`err.*.unarchive*`), право й листи — у секції PROJECTS:unarchive (P8a), тут не повторюються.
-- ⚠ kz — робочий переклад, на звірку термінологу. {year} — рік проєкту; {minDate}/{maxDate}/{suggested} — дати майданчика.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.unarchive.action', N'en', N'Return from archive…', 1),
    (N'projects.unarchive.desc', N'en', N'Returns the archived project to work with a new window. If its year has already been moved to the archive storage, the data come back tonight.', 1),
    (N'projects.unarchive.title', N'en', N'Return {code} from the archive', 1),
    (N'projects.unarchive.consequence', N'en', N'If year {year} has already been moved to the archive storage, its data will be moved back to the working storage tonight and the archive copy of that year will be removed. This applies to all projects of {year}: the other projects stay archived and can be archived again later. If the year has not been moved yet, the project returns to work at once. If an earlier return of the year did not finish, this can take several minutes; the page then shows the progress.', 1),
    (N'projects.unarchive.reason', N'en', N'Reason', 1),
    (N'projects.unarchive.reasonHint', N'en', N'Saved in the audit log and sent to the project owner.', 1),
    (N'projects.unarchive.reasonNeeded', N'en', N'Enter the reason.', 1),
    (N'projects.unarchive.windowEnd', N'en', N'New last day of the project window', 1),
    (N'projects.unarchive.windowEndHint', N'en', N'At least {minDate}. Suggested: {suggested}.', 1),
    (N'projects.unarchive.windowEndMissing', N'en', N'Choose the new last day of the window.', 1),
    (N'projects.unarchive.windowEndTooEarly', N'en', N'The window must last at least until {minDate}.', 1),
    (N'projects.unarchive.windowEndTooLate', N'en', N'The window can last at most until {maxDate}.', 1),
    (N'projects.unarchive.windowUnknown', N'en', N'The current window of the project is not known yet.', 1),
    (N'projects.unarchive.confirm', N'en', N'Return from archive', 1),
    (N'projects.unarchive.scheduled', N'en', N'The return from the archive is scheduled for tonight', 1),
    (N'projects.unarchive.done', N'en', N'Project {code} is back in work', 1),
    (N'projects.unarchive.pending', N'en', N'Return scheduled for tonight', 1),
    (N'projects.unarchive.pendingHint', N'en', N'The data of year {year} will be moved back from the archive storage tonight; after that the project returns to work.', 1),
    (N'projects.unarchive.pendingReason', N'en', N'The return is already scheduled for tonight.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.unarchive.action', N'ru', N'Вернуть из архива…'),
    (N'projects.unarchive.action', N'kz', N'Мұрағаттан қайтару…'),
    (N'projects.unarchive.desc', N'ru', N'Возвращает архивный проект в работу с новым окном. Если его год уже перенесён в архивное хранилище, данные вернутся этой ночью.'),
    (N'projects.unarchive.desc', N'kz', N'Мұрағаттағы жобаны жаңа тереземен жұмысқа қайтарады. Егер оның жылы мұрағат қоймасына көшірілген болса, деректер осы түні қайтарылады.'),
    (N'projects.unarchive.title', N'ru', N'Вернуть {code} из архива'),
    (N'projects.unarchive.title', N'kz', N'{code} жобасын мұрағаттан қайтару'),
    (N'projects.unarchive.consequence', N'ru', N'Если год {year} уже перенесён в архивное хранилище, этой ночью его данные будут перенесены обратно в рабочее хранилище, а архивная копия этого года будет удалена. Это касается всех проектов {year} года: остальные проекты остаются в архиве, и их можно будет заархивировать снова. Если год ещё не переносился, проект вернётся в работу сразу. Если прошлый возврат этого года не завершился, это может занять несколько минут; ход будет виден на странице.'),
    (N'projects.unarchive.consequence', N'kz', N'Егер {year} жылы мұрағат қоймасына көшірілген болса, осы түні оның деректері жұмыс қоймасына қайта көшіріледі, ал сол жылдың мұрағаттық көшірмесі жойылады. Бұл {year} жылдың барлық жобаларына қатысты: қалған жобалар мұрағатта қалады және оларды кейін қайта мұрағаттауға болады. Егер жыл әлі көшірілмесе, жоба жұмысқа бірден қайтарылады. Егер осы жылдың алдыңғы қайтаруы аяқталмаса, бұл бірнеше минут алуы мүмкін; барысы бетте көрінеді.'),
    (N'projects.unarchive.reason', N'ru', N'Причина'),
    (N'projects.unarchive.reason', N'kz', N'Себебі'),
    (N'projects.unarchive.reasonHint', N'ru', N'Сохраняется в журнале аудита и отправляется владельцу проекта.'),
    (N'projects.unarchive.reasonHint', N'kz', N'Аудит журналында сақталады және жоба иесіне жіберіледі.'),
    (N'projects.unarchive.reasonNeeded', N'ru', N'Укажите причину.'),
    (N'projects.unarchive.reasonNeeded', N'kz', N'Себебін көрсетіңіз.'),
    (N'projects.unarchive.windowEnd', N'ru', N'Новый последний день окна проекта'),
    (N'projects.unarchive.windowEnd', N'kz', N'Жоба терезесінің жаңа соңғы күні'),
    (N'projects.unarchive.windowEndHint', N'ru', N'Не раньше {minDate}. Предлагается: {suggested}.'),
    (N'projects.unarchive.windowEndHint', N'kz', N'{minDate} күнінен ерте емес. Ұсынылады: {suggested}.'),
    (N'projects.unarchive.windowEndMissing', N'ru', N'Выберите новый последний день окна.'),
    (N'projects.unarchive.windowEndMissing', N'kz', N'Терезенің жаңа соңғы күнін таңдаңыз.'),
    (N'projects.unarchive.windowEndTooEarly', N'ru', N'Окно должно длиться не меньше чем до {minDate}.'),
    (N'projects.unarchive.windowEndTooEarly', N'kz', N'Терезе кемінде {minDate} дейін созылуы керек.'),
    (N'projects.unarchive.windowEndTooLate', N'ru', N'Окно может длиться не дольше чем до {maxDate}.'),
    (N'projects.unarchive.windowEndTooLate', N'kz', N'Терезе ең көбі {maxDate} дейін созыла алады.'),
    (N'projects.unarchive.windowUnknown', N'ru', N'Текущее окно проекта ещё неизвестно.'),
    (N'projects.unarchive.windowUnknown', N'kz', N'Жобаның ағымдағы терезесі әлі белгісіз.'),
    (N'projects.unarchive.confirm', N'ru', N'Вернуть из архива'),
    (N'projects.unarchive.confirm', N'kz', N'Мұрағаттан қайтару'),
    (N'projects.unarchive.scheduled', N'ru', N'Возврат из архива запланирован на эту ночь'),
    (N'projects.unarchive.scheduled', N'kz', N'Мұрағаттан қайтару осы түнге жоспарланды'),
    (N'projects.unarchive.done', N'ru', N'Проект {code} снова в работе'),
    (N'projects.unarchive.done', N'kz', N'{code} жобасы қайтадан жұмыста'),
    (N'projects.unarchive.pending', N'ru', N'Возврат запланирован на ночь'),
    (N'projects.unarchive.pending', N'kz', N'Қайтару түнге жоспарланған'),
    (N'projects.unarchive.pendingHint', N'ru', N'Этой ночью данные {year} года будут перенесены обратно из архивного хранилища; после этого проект вернётся в работу.'),
    (N'projects.unarchive.pendingHint', N'kz', N'Осы түні {year} жылдың деректері мұрағат қоймасынан қайта көшіріледі; содан кейін жоба жұмысқа қайтарылады.'),
    (N'projects.unarchive.pendingReason', N'ru', N'Возврат уже запланирован на эту ночь.'),
    (N'projects.unarchive.pendingReason', N'kz', N'Қайтару осы түнге жоспарланып қойған.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:unarchive-ui ── кінець секції ──
