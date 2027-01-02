-- RDS:bases-tables (F448): a source may start from a table of a permit or a registry.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'rds.check.registryMissing', N'en', N'There are no entries of registry "{registry}" to read. Check the code and that you may view the registry; then check the dataset again.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'rds.check.registryMissing', N'ru', N'Записей реестра «{registry}» для чтения нет. Проверьте код и можете ли вы просматривать этот реестр, затем проверьте набор снова.'),
    (N'rds.check.registryMissing', N'kz', N'«{registry}» тізілімінің оқылатын жазбалары жоқ. Кодты және бұл тізілімді көре алатыныңызды тексеріп, жинақты қайта тексеріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'rds.check.baseNotBuilt', N'en',
     N'This version cannot read the rows of a source that starts from a table of a permit, a registry or the gas composition yet. A draft may keep such a source until the next update; to publish or preview now, remove it.',
     N'This version cannot read the rows of a source that starts from the gas composition yet. A draft may keep such a source until the next update; to publish or preview now, remove it.'),
    (N'rds.check.baseNotBuilt', N'ru',
     N'Эта версия ещё не умеет читать строки источника, который начинается с таблицы разрешения, реестра или состава газа. Черновик может хранить такой источник до следующего обновления; чтобы опубликовать или просмотреть набор сейчас, уберите его.',
     N'Эта версия ещё не умеет читать строки источника, который начинается с состава газа. Черновик может хранить такой источник до следующего обновления; чтобы опубликовать или просмотреть набор сейчас, уберите его.'),
    (N'rds.check.baseNotBuilt', N'kz',
     N'Бұл нұсқа рұқсат кестесінен, тізілімнен немесе газ құрамынан басталатын дереккөздің жолдарын әлі оқи алмайды. Жарияланбаған нұсқа мұндай дереккөзді келесі жаңартуға дейін сақтай алады; жинақты қазір жариялау немесе қарау үшін оны алып тастаңыз.',
     N'Бұл нұсқа газ құрамынан басталатын дереккөздің жолдарын әлі оқи алмайды. Жарияланбаған нұсқа мұндай дереккөзді келесі жаңартуға дейін сақтай алады; жинақты қазір жариялау немесе қарау үшін оны алып тастаңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
