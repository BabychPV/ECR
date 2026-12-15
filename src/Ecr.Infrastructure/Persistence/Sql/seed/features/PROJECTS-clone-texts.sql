-- PROJECTS:clone-texts ── project-window етап 8: клон не копіює маршрут погодження, доступи й довідники
-- (CloneProjectHandler: шаблони з версіями й правилами, політика, пояс, вікно, режим власника).
-- Змінені тексти наявних ключів: нове значення стоїть і в джерелі MERGE; епілог оновлює, лише поки в базі старе.
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'periods.cloneHint', N'ru',
     N'Копируются справочники, настройки и состав листов. Данные не копируются.',
     N'Копируются шаблоны с версиями и правилами, политика периодов, часовой пояс и окно проекта. Маршрут согласования, доступы и данные не копируются.'),
    (N'periods.cloneHint', N'kz',
     N'Анықтамалықтар, баптаулар және парақтар құрамы көшіріледі. Деректер көшірілмейді.',
     N'Нұсқалары мен ережелері бар үлгілер, кезең саясаты, уақыт белдеуі және жоба терезесі көшіріледі. Келісу маршруты, қолжетімділік және деректер көшірілмейді.'),
    (N'periods.cloneHint', N'en',
     N'Registries, settings and the sheet composition are copied. Data is not.',
     N'Templates with their versions and rules, the period policy, time zone and project window are copied. The approval route, access and data are not.'),
    (N'projects.lifecycle.clone.desc', N'ru',
     N'Создать новый черновик с теми же шаблонами, настройками и маршрутом согласования — например, на следующий год. Документы и значения не копируются.',
     N'Создать новый черновик с теми же шаблонами, настройками и окном проекта — например, на следующий год. Маршрут согласования, доступы, документы и значения не копируются.'),
    (N'projects.lifecycle.clone.desc', N'kz',
     N'Сол үлгілер, баптаулар және келісу маршрутымен жаңа нобай жоба құру — мысалы, келесі жылға. Құжаттар мен мәндер көшірілмейді.',
     N'Сол үлгілер, баптаулар және жоба терезесімен жаңа нобай жоба құру — мысалы, келесі жылға. Келісу маршруты, қолжетімділік, құжаттар мен мәндер көшірілмейді.'),
    (N'projects.lifecycle.clone.desc', N'en',
     N'Create a new draft project with the same templates, settings and approval route — for example for next year. Documents and values are not copied.',
     N'Create a new draft project with the same templates, settings and project window — for example for next year. The approval route, access, documents and values are not copied.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
