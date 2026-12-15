-- PROJECTS:archive-settings ── ✎ project-window (етап 7, порція 2, P1): системні перемикачі архіву — автопозначка й нічне перенесення (глобальне Project.Manage) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'projects.archiveSettings.action', N'en', N'Archive settings…', 1),
    (N'projects.archiveSettings.actionDesc', N'en', N'Whether the system marks projects archived and moves archived years to the archive by itself. Applies to all projects.', 1),
    (N'projects.archiveSettings.title', N'en', N'Archive settings', 1),
    (N'projects.archiveSettings.allProjects', N'en', N'These switches apply to all projects in the system, not only to this one.', 1),
    (N'projects.archiveSettings.autoMark', N'en', N'Mark projects archived automatically', 1),
    (N'projects.archiveSettings.autoMarkHint', N'en', N'When the window of a project has closed and its year is ready, the system marks the project archived. Data is not moved by this.', 1),
    (N'projects.archiveSettings.transfer', N'en', N'Move archived years to the archive at night', 1),
    (N'projects.archiveSettings.transferHint', N'en', N'When every project of a year is archived and the year is ready, the system moves the data of that year to the archive storage at night. On unless you switch it off.', 1),
    (N'projects.archiveSettings.transferOff', N'en', N'Archived years stay in the working storage until the transfer is switched on again.', 1),
    (N'projects.archiveSettings.loading', N'en', N'Loading current values…', 1),
    (N'projects.archiveSettings.unchanged', N'en', N'Nothing has changed.', 1),
    (N'projects.archiveSettings.saved', N'en', N'Archive settings saved', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'projects.archiveSettings.action', N'ru', N'Настройки архива…'),
    (N'projects.archiveSettings.action', N'kz', N'Мұрағат баптаулары…'),
    (N'projects.archiveSettings.actionDesc', N'ru', N'Помечает ли система проекты архивными и переносит ли архивные годы в архив сама. Действует на все проекты.'),
    (N'projects.archiveSettings.actionDesc', N'kz', N'Жүйе жобаларды мұрағатталған деп өзі белгілей ме және мұрағатталған жылдарды мұрағатқа өзі көшіре ме. Барлық жобаларға әсер етеді.'),
    (N'projects.archiveSettings.title', N'ru', N'Настройки архива'),
    (N'projects.archiveSettings.title', N'kz', N'Мұрағат баптаулары'),
    (N'projects.archiveSettings.allProjects', N'ru', N'Эти переключатели действуют на все проекты системы, а не только на этот.'),
    (N'projects.archiveSettings.allProjects', N'kz', N'Бұл ауыстырғыштар тек осы жобаға емес, жүйедегі барлық жобаларға әсер етеді.'),
    (N'projects.archiveSettings.autoMark', N'ru', N'Помечать проекты архивными автоматически'),
    (N'projects.archiveSettings.autoMark', N'kz', N'Жобаларды мұрағатталған деп автоматты түрде белгілеу'),
    (N'projects.archiveSettings.autoMarkHint', N'ru', N'Когда окно проекта закрылось и его год готов, система помечает проект архивным. Данные при этом не переносятся.'),
    (N'projects.archiveSettings.autoMarkHint', N'kz', N'Жобаның терезесі жабылып, оның жылы дайын болғанда, жүйе жобаны мұрағатталған деп белгілейді. Бұл кезде деректер көшірілмейді.'),
    (N'projects.archiveSettings.transfer', N'ru', N'Переносить архивные годы в архив ночью'),
    (N'projects.archiveSettings.transfer', N'kz', N'Мұрағатталған жылдарды түнде мұрағатқа көшіру'),
    (N'projects.archiveSettings.transferHint', N'ru', N'Когда все проекты года помечены архивными и год готов, система ночью переносит данные этого года в архивное хранилище. Включено, пока вы его не выключите.'),
    (N'projects.archiveSettings.transferHint', N'kz', N'Жылдың барлық жобалары мұрағатталған және жыл дайын болғанда, жүйе сол жылдың деректерін түнде мұрағат қоймасына көшіреді. Сіз өшірмейінше қосулы.'),
    (N'projects.archiveSettings.transferOff', N'ru', N'Архивные годы остаются в рабочем хранилище, пока перенос снова не включат.'),
    (N'projects.archiveSettings.transferOff', N'kz', N'Тасымалдау қайта қосылмайынша, мұрағатталған жылдар жұмыс қоймасында қалады.'),
    (N'projects.archiveSettings.loading', N'ru', N'Загружаются текущие значения…'),
    (N'projects.archiveSettings.loading', N'kz', N'Ағымдағы мәндер жүктелуде…'),
    (N'projects.archiveSettings.unchanged', N'ru', N'Ничего не изменено.'),
    (N'projects.archiveSettings.unchanged', N'kz', N'Ештеңе өзгерген жоқ.'),
    (N'projects.archiveSettings.saved', N'ru', N'Настройки архива сохранены'),
    (N'projects.archiveSettings.saved', N'kz', N'Мұрағат баптаулары сақталды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PROJECTS:archive-settings ── кінець секції ──
