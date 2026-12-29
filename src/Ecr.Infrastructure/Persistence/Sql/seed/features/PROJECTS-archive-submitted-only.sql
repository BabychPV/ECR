-- PROJECTS:archive-submitted-only ── ✎ рішення власника 16.12: готовність року = усі ПОДАНІ аркуші погоджені; ніколи не
-- подані не блокують. Змінені тексти наявних ключів (нове значення стоїть і в джерелі MERGE; епілог оновлює, лише поки в базі старе) ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'projects.archiveReadiness.ready', N'en',
     N'The year is ready: every expected sheet is approved or marked as not submitted.',
     N'The year is ready: every submitted sheet is approved or marked as not submitted. Sheets that were never submitted do not hold the archive.'),
    (N'projects.archiveReadiness.ready', N'ru',
     N'Год готов: каждый ожидаемый лист согласован или отмечен «не подаётся».',
     N'Год готов: каждый поданный лист согласован или отмечен «не подаётся». Ни разу не поданные листы архив не держат.'),
    (N'projects.archiveReadiness.ready', N'kz',
     N'Жыл дайын: әр күтілетін парақ келісілген немесе «тапсырылмайды» деп белгіленген.',
     N'Жыл дайын: әр тапсырылған парақ келісілген немесе «тапсырылмайды» деп белгіленген. Ешқашан тапсырылмаған парақтар мұрағатты ұстамайды.'),
    (N'projects.archiveReadiness.docCount', N'en',
     N'{count} sheet-month(s) not submitted',
     N'{count} sheet-period(s) returned for rework'),
    (N'projects.archiveReadiness.docCount', N'ru',
     N'Не подано листов×месяцев: {count}',
     N'Возвращено на доработку листов×периодов: {count}'),
    (N'projects.archiveReadiness.docCount', N'kz',
     N'Тапсырылмаған парақ×ай: {count}',
     N'Пысықтауға қайтарылған парақ×кезең: {count}'),
    (N'notifications.projectArchiveNotReady.body', N'en',
     N'The window of project {code} is closed, but the year is not ready for the archive, so the project is not marked archived. Reasons: {reasons}. Sheets waiting ({count}):{sheets}Approve the submitted sheets, submit the rest or mark them as not submitted. Open the project: {link}',
     N'The window of project {code} is closed, but the year is not ready for the archive, so the project is not marked archived. Reasons: {reasons}. Sheets waiting ({count}):{sheets}Approve the submitted sheets, resubmit the returned ones or mark them as not submitted. Open the project: {link}'),
    (N'notifications.projectArchiveNotReady.body', N'ru',
     N'Окно проекта {code} закрыто, но год не готов к архиву, поэтому проект не отмечен архивным. Причины: {reasons}. Ожидаемые листы ({count}):{sheets}Согласуйте поданные листы, подайте остальные или отметьте их как неподаваемые. Открыть проект: {link}',
     N'Окно проекта {code} закрыто, но год не готов к архиву, поэтому проект не отмечен архивным. Причины: {reasons}. Ожидаемые листы ({count}):{sheets}Согласуйте поданные листы, подайте повторно возвращённые или отметьте их как неподаваемые. Открыть проект: {link}'),
    (N'notifications.projectArchiveNotReady.body', N'kz',
     N'{code} жобасының терезесі жабылды, бірақ жыл мұрағатқа дайын емес, сондықтан жоба мұрағаттық деп белгіленбеді. Себептері: {reasons}. Күтілетін парақтар ({count}):{sheets}Ұсынылған парақтарды келісіңіз, қалғандарын ұсыныңыз немесе оларды ұсынылмайтын деп белгілеңіз. Жобаны ашу: {link}',
     N'{code} жобасының терезесі жабылды, бірақ жыл мұрағатқа дайын емес, сондықтан жоба мұрағаттық деп белгіленбеді. Себептері: {reasons}. Күтілетін парақтар ({count}):{sheets}Ұсынылған парақтарды келісіңіз, қайтарылғандарын қайта ұсыныңыз немесе оларды ұсынылмайтын деп белгілеңіз. Жобаны ашу: {link}'),
    (N'notifications.projectArchived.body', N'en',
     N'Project {code} was marked archived automatically: its window is closed and every expected sheet is approved or marked as not submitted. The data can no longer be edited. Open the project: {link}',
     N'Project {code} was marked archived automatically: its window is closed and every submitted sheet is approved or marked as not submitted. The data can no longer be edited. Open the project: {link}'),
    (N'notifications.projectArchived.body', N'ru',
     N'Проект {code} автоматически отмечен архивным: его окно закрыто, и каждый ожидаемый лист согласован или отмечен как неподаваемый. Данные больше нельзя редактировать. Открыть проект: {link}',
     N'Проект {code} автоматически отмечен архивным: его окно закрыто, и каждый поданный лист согласован или отмечен как неподаваемый. Данные больше нельзя редактировать. Открыть проект: {link}'),
    (N'notifications.projectArchived.body', N'kz',
     N'{code} жобасы автоматты түрде мұрағаттық деп белгіленді: оның терезесі жабық және әр күтілетін парақ келісілген немесе ұсынылмайтын деп белгіленген. Деректерді енді өңдеуге болмайды. Жобаны ашу: {link}',
     N'{code} жобасы автоматты түрде мұрағаттық деп белгіленді: оның терезесі жабық және әр ұсынылған парақ келісілген немесе ұсынылмайтын деп белгіленген. Деректерді енді өңдеуге болмайды. Жобаны ашу: {link}')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-submitted-only ── кінець секції ──
