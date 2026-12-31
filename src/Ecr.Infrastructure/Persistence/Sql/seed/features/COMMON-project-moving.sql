-- COMMON:project-moving -- F380: a page opened while its project is being moved to another version of the template
-- kz: a working translation, for the terminologist to check.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'common.projectMoving', N'ru', N'Проект переводится на новую версию шаблона. Когда это закончится, данные появятся здесь сами.'),
    (N'common.projectMovingKept', N'ru', N'Проект переводится на новую версию шаблона. Здесь показано то, что было до перевода, и сохранить сейчас ничего нельзя. Когда перевод закончится, страница прочитается заново сама.'),
    (N'grid.typedBeforeMove', N'ru', N'Вы ввели это до того, как страница показала новую версию шаблона. Проверьте, что столбец означает то же самое, и сохраните ещё раз.'),
    (N'grid.typedColumnGone', N'ru', N'Значение «{value}» в столбце «{column}» не сохранено: пока вы его вводили, столбец убрали или закрыли для правки. Проверьте таблицу и введите его там, где оно теперь нужно.'),
    (N'grid.typedColumnGone', N'kz', N'«{column}» бағанындағы «{value}» мәні сақталмады: сіз оны енгізіп жатқанда, баған алып тасталды немесе өңдеуге жабылды. Кестені тексеріп, мәнді енді қажет жерге енгізіңіз.'),
    (N'common.projectMoving', N'kz', N'Жоба үлгінің жаңа нұсқасына ауыстырылуда. Бұл аяқталғанда, деректер осында өздігінен пайда болады.'),
    (N'common.projectMovingKept', N'kz', N'Жоба үлгінің жаңа нұсқасына ауыстырылуда. Мұнда ауыстыруға дейінгі деректер көрсетілген, қазір ештеңе сақтау мүмкін емес. Ауыстыру аяқталғанда, бет өздігінен қайта оқылады.'),
    (N'grid.typedBeforeMove', N'kz', N'Сіз мұны бет үлгінің жаңа нұсқасын көрсеткенге дейін енгіздіңіз. Баған бұрынғы мағынаны білдіретінін тексеріп, қайта сақтаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'common.projectMoving', N'en', N'The project is being moved to a new version of the template. When that is finished, the data will appear here by itself.', 1),
    (N'common.projectMovingKept', N'en', N'The project is being moved to a new version of the template. What you see is from before the move, and nothing can be saved now. When the move is finished, the page is read again by itself.', 1),
    (N'grid.typedColumnGone', N'en', N'“{value}” in the column “{column}” was not saved: while you were typing it, the column was removed or closed for editing. Check the table and type the value where it belongs now.', 1),
    (N'grid.typedBeforeMove', N'en', N'You typed this before the page showed the new version of the template. Check that the column still means the same, then save again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
