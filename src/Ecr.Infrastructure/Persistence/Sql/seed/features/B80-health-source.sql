-- B80:health-source ── ru/kz B80 N6: ворота зв'язки HSE400 → Land на сторінці «Здоров'я системи»; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'health.facts.hse400Source', N'ru', N'Шаблон-источник {template}: допуск'),
    (N'health.facts.hse400Source', N'kz', N'{template} бастапқы үлгісі: рұқсат'),
    (N'health.facts.hse400Source.any', N'ru', N'Все введённые данные (утверждение не требуется)'),
    (N'health.facts.hse400Source.any', N'kz', N'Барлық енгізілген деректер (бекіту қажет емес)'),
    (N'health.facts.hse400Source.approvedOnly', N'ru', N'Только утверждённые периоды'),
    (N'health.facts.hse400Source.approvedOnly', N'kz', N'Тек бекітілген кезеңдер'),
    (N'health.facts.hse400Source.approvedMonths', N'ru', N'утверждено периодов года: {count}'),
    (N'health.facts.hse400Source.approvedMonths', N'kz', N'жылдың бекітілген кезеңдері: {count}'),
    (N'health.hse400SourceWarning.title', N'ru', N'Не все периоды шаблона-источника {template} утверждены'),
    (N'health.hse400SourceWarning.title', N'kz', N'{template} бастапқы үлгісінің барлық кезеңдері бекітілмеген'),
    (N'health.hse400SourceWarning.textAny', N'ru', N'Расчёты, которые читают {template}, ещё берут все введённые данные, включая неутверждённые периоды. Утвердите периоды, затем переключите допуск на «Только утверждённые периоды».'),
    (N'health.hse400SourceWarning.textAny', N'kz', N'{template} үлгісін оқитын есептеулер әлі де барлық енгізілген деректерді, соның ішінде бекітілмеген кезеңдерді алады. Кезеңдерді бекітіп, рұқсатты «Тек бекітілген кезеңдер» күйіне ауыстырыңыз.'),
    (N'health.hse400SourceWarning.textApprovedOnly', N'ru', N'Период с введёнными данными {template} не утверждён: у расчётов, которые его читают, нет данных за этот период. Утвердите период в документе {template}.'),
    (N'health.hse400SourceWarning.textApprovedOnly', N'kz', N'{template} деректері енгізілген кезең бекітілмеген: оны оқитын есептеулерде бұл кезең үшін дерек жоқ. {template} құжатында кезеңді бекітіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- B80:health-source ── кінець секції ──
-- B80:health-source ── B80 N6: ворота HSE400 → Land у фактах і попередження; ru/kz — порцією B80:health-source вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'health.facts.hse400Source', N'en', N'Source template {template}: gate', 1),
    (N'health.facts.hse400Source.any', N'en', N'All entered data (approval not required)', 1),
    (N'health.facts.hse400Source.approvedOnly', N'en', N'Approved periods only', 1),
    (N'health.facts.hse400Source.approvedMonths', N'en', N'periods of the year approved: {count}', 1),
    (N'health.hse400SourceWarning.title', N'en', N'Not every period of source template {template} is approved', 1),
    (N'health.hse400SourceWarning.textAny', N'en', N'Calculations that read {template} still use all entered data, including periods that are not approved. Approve the periods, then switch the gate to «Approved periods only».', 1),
    (N'health.hse400SourceWarning.textApprovedOnly', N'en', N'A period with entered {template} data is not approved, so calculations that read it have no data for that period. Approve the period in the {template} document.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- B80:health-source ── кінець секції ──
