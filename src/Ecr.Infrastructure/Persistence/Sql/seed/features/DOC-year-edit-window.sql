-- B14:year-edit-window ── ru/kz: b14 document-move (D-579, рішення людини 25.11) — «вікно редагування = рік проєкту + зміщення» шаблону; власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'templates.yearEditWindow', N'ru', N'Правило по умолчанию в проекте'),
    (N'templates.yearEditWindow', N'kz', N'Жобадағы әдепкі ереже'),
    (N'templates.yearEditWindowProjectYear', N'ru', N'Всё окно: годовые данные'),
    (N'templates.yearEditWindowProjectYear', N'kz', N'Бүкіл терезе: жылдық деректер'),
    (N'templates.yearEditWindowPeriodState', N'ru', N'Как в проекте'),
    (N'templates.yearEditWindowPeriodState', N'kz', N'Жобадағыдай'),
    (N'templates.yearEditWindowHint', N'ru', N'Правило, которое проект получает при присоединении этого шаблона; дальше оно меняется для каждого проекта на вкладке «Шаблоны» проекта. «Всё окно: годовые данные» значит, что в месячном проекте годовые данные можно править до конца окна независимо от закрытых периодов.'),
    (N'templates.yearEditWindowHint', N'kz', N'Осы үлгі жобаға қосылғанда жоба алатын ереже; кейін ол әр жоба үшін жобаның «Үлгілер» қойындысында өзгертіледі. «Бүкіл терезе: жылдық деректер» дегеніміз — айлық жобада жылдық деректерді жабық кезеңдерге қарамастан терезе соңына дейін өңдеуге болады.'),
    (N'templates.yearEditWindowOn', N'ru', N'Правило по умолчанию: всё окно для годовых данных'),
    (N'templates.yearEditWindowOn', N'kz', N'Әдепкі ереже: жылдық деректер үшін бүкіл терезе'),
    (N'templates.yearEditWindowOff', N'ru', N'Правило по умолчанию: как в проекте'),
    (N'templates.yearEditWindowOff', N'kz', N'Әдепкі ереже: жобадағыдай'),
    (N'templates.yearEditWindowSaved', N'ru', N'Правило по умолчанию сохранено'),
    (N'templates.yearEditWindowSaved', N'kz', N'Әдепкі ереже сақталды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- B14:year-edit-window ── кінець секції ──
-- B14:year-edit-window ── en; ru/kz — порцією B14:year-edit-window вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'templates.yearEditWindow', N'en', N'Default rule in a project', 1),
    (N'templates.yearEditWindowProjectYear', N'en', N'Whole window: year data', 1),
    (N'templates.yearEditWindowPeriodState', N'en', N'As in the project', 1),
    (N'templates.yearEditWindowHint', N'en', N'The rule a project gets when this template is attached to it; afterwards it is changed per project on the Templates tab of the project. “Whole window: year data” means that in a monthly project year data can be edited until the window ends, regardless of closed periods.', 1),
    (N'templates.yearEditWindowOn', N'en', N'Default rule: whole window for year data', 1),
    (N'templates.yearEditWindowOff', N'en', N'Default rule: as in the project', 1),
    (N'templates.yearEditWindowSaved', N'en', N'Default rule saved', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- B14:year-edit-window ── кінець секції ──
