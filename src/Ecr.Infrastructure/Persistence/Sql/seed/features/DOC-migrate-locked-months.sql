-- DOC:migrate-locked-months -- a move to another template version never changes what a submitted or approved month shows: ru/kz --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'ru', N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: {months}. Колонки: {columns}. В годовом шаблоне эти значения общие для всех месяцев (там можно менять только формулу простого итога по месяцам), или их даёт другая привязка методологии, или новая версия добавляет либо скрывает колонку; что получится, видно только после расчёта. Верните эти месяцы в работу, перенесите документы и утвердите месяцы снова. Новую колонку можно вместо этого добавить с шаблоном следующего года.'),
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'kz', N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: {months}. Бағандар: {columns}. Жылдық үлгіде бұл мәндер барлық айларға ортақ (онда тек айлардың қарапайым қорытындысының формуласын өзгертуге болады) немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа баған қосады не жасырады; нәтиже есептеуден кейін ғана белгілі болады. Осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз. Жаңа бағанды оның орнына келесі жылдың үлгісімен қосуға болады.'),
    (N'documents.migrateRefusalLockedMonths', N'ru', N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: в годовом шаблоне эти значения общие для всех месяцев (там можно менять только формулу простого итога по месяцам), или их даёт другая привязка методологии, или новая версия добавляет либо скрывает колонку. Колонки названы ниже. Верните месяцы из списка в работу, перенесите документы и утвердите месяцы снова. Новую колонку можно вместо этого добавить с шаблоном следующего года.'),
    (N'documents.migrateRefusalLockedMonths', N'kz', N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: жылдық үлгіде бұл мәндер барлық айларға ортақ (онда тек айлардың қарапайым қорытындысының формуласын өзгертуге болады) немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа баған қосады не жасырады. Бағандар төменде көрсетілген. Тізімдегі айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз. Жаңа бағанды оның орнына келесі жылдың үлгісімен қосуға болады.'),
    (N'documents.migrateKindDefaultValue', N'ru', N'Другое значение по умолчанию'),
    (N'documents.migrateKindDefaultValue', N'kz', N'Басқа әдепкі мән'),
    (N'documents.migrateKindLockedMonthValue', N'ru', N'Изменится или исчезнет в утверждённых месяцах'),
    (N'documents.migrateKindLockedMonthValue', N'kz', N'Бекітілген айларда өзгереді немесе көрінбейді'),
    (N'documents.migrateKindLockedMonthRowsAppear', N'ru', N'В утверждённых месяцах появятся пустые строки'),
    (N'documents.migrateKindLockedMonthRowsAppear', N'kz', N'Бекітілген айларда бос жолдар пайда болады'),
    (N'documents.migrateKindLockedMonthRowsDisappear', N'ru', N'В утверждённых месяцах исчезнут пустые строки'),
    (N'documents.migrateKindLockedMonthRowsDisappear', N'kz', N'Бекітілген айларда бос жолдар жойылады'),
    (N'documents.migrateKindYearTotalFormula', N'ru', N'Итог за год: считается иначе, в утверждённых месяцах он может измениться'),
    (N'documents.migrateKindYearTotalFormula', N'kz', N'Жылдық қорытынды: басқаша есептеледі, бекітілген айларда ол өзгеруі мүмкін')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'en', N'The move would change values that submitted or approved months show: {months}. Columns: {columns}. In a year template these values are shared by all months (there only the formula of a plain total of the months may change), or another methodology binding gives them, or the new version adds or hides the column; the result is known only after the calculation. Return these months to work, move the documents, then approve the months again. A new column can instead be added with the template of the next year.', 1),
    (N'documents.migrateRefusalLockedMonths', N'en', N'The move would change values that submitted or approved months show: in a year template these values are shared by all months (there only the formula of a plain total of the months may change), or another methodology binding gives them, or the new version adds or hides the column. The columns are named below. Return the listed months to work, move the documents, then approve the months again. A new column can instead be added with the template of the next year.', 1),
    (N'documents.migrateKindDefaultValue', N'en', N'Another default value', 1),
    (N'documents.migrateKindLockedMonthValue', N'en', N'Would change or disappear in approved months', 1),
    (N'documents.migrateKindLockedMonthRowsAppear', N'en', N'Empty rows will appear in approved months', 1),
    (N'documents.migrateKindLockedMonthRowsDisappear', N'en', N'Empty rows will disappear from approved months', 1),
    (N'documents.migrateKindYearTotalFormula', N'en', N'Total of the year: calculated in another way, it may change in approved months', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'documents.migrateKindYearTotalFormula', N'en', N'Total of the year: another formula, it may change in approved months', N'Total of the year: calculated in another way, it may change in approved months'),
    (N'documents.migrateKindYearTotalFormula', N'ru', N'Итог за год: другая формула, в утверждённых месяцах он может измениться', N'Итог за год: считается иначе, в утверждённых месяцах он может измениться'),
    (N'documents.migrateKindYearTotalFormula', N'kz', N'Жылдық қорытынды: басқа формула, бекітілген айларда ол өзгеруі мүмкін', N'Жылдық қорытынды: басқаша есептеледі, бекітілген айларда ол өзгеруі мүмкін')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOC:migrate-locked-months -- end of section --

-- DOC:migrate-locked-months -- changed texts: which formula of a year template may change under an approved month --
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'ru',
     N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: {months}. Колонки: {columns}. В годовом шаблоне эти значения общие для всех месяцев, или их даёт другая привязка методологии, или новая версия добавляет либо скрывает колонку; что получится, видно только после расчёта. Верните эти месяцы в работу, перенесите документы и утвердите месяцы снова. Новую колонку можно вместо этого добавить с шаблоном следующего года.',
     N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: {months}. Колонки: {columns}. В годовом шаблоне эти значения общие для всех месяцев (там можно менять только формулу простого итога по месяцам), или их даёт другая привязка методологии, или новая версия добавляет либо скрывает колонку; что получится, видно только после расчёта. Верните эти месяцы в работу, перенесите документы и утвердите месяцы снова. Новую колонку можно вместо этого добавить с шаблоном следующего года.'),
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'kz',
     N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: {months}. Бағандар: {columns}. Жылдық үлгіде бұл мәндер барлық айларға ортақ немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа баған қосады не жасырады; нәтиже есептеуден кейін ғана белгілі болады. Осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз. Жаңа бағанды оның орнына келесі жылдың үлгісімен қосуға болады.',
     N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: {months}. Бағандар: {columns}. Жылдық үлгіде бұл мәндер барлық айларға ортақ (онда тек айлардың қарапайым қорытындысының формуласын өзгертуге болады) немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа баған қосады не жасырады; нәтиже есептеуден кейін ғана белгілі болады. Осы айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз. Жаңа бағанды оның орнына келесі жылдың үлгісімен қосуға болады.'),
    (N'documents.migrateRefusalLockedMonths', N'ru',
     N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: в годовом шаблоне эти значения общие для всех месяцев, или их даёт другая привязка методологии, или новая версия добавляет либо скрывает колонку. Колонки названы ниже. Верните месяцы из списка в работу, перенесите документы и утвердите месяцы снова. Новую колонку можно вместо этого добавить с шаблоном следующего года.',
     N'Перенос изменил бы значения, которые показывают поданные или утверждённые месяцы: в годовом шаблоне эти значения общие для всех месяцев (там можно менять только формулу простого итога по месяцам), или их даёт другая привязка методологии, или новая версия добавляет либо скрывает колонку. Колонки названы ниже. Верните месяцы из списка в работу, перенесите документы и утвердите месяцы снова. Новую колонку можно вместо этого добавить с шаблоном следующего года.'),
    (N'documents.migrateRefusalLockedMonths', N'kz',
     N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: жылдық үлгіде бұл мәндер барлық айларға ортақ немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа баған қосады не жасырады. Бағандар төменде көрсетілген. Тізімдегі айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз. Жаңа бағанды оның орнына келесі жылдың үлгісімен қосуға болады.',
     N'Көшіру тапсырылған немесе бекітілген айлар көрсететін мәндерді өзгертер еді: жылдық үлгіде бұл мәндер барлық айларға ортақ (онда тек айлардың қарапайым қорытындысының формуласын өзгертуге болады) немесе оларды әдістеменің басқа байланысы береді, немесе жаңа нұсқа баған қосады не жасырады. Бағандар төменде көрсетілген. Тізімдегі айларды жұмысқа қайтарып, құжаттарды көшіріңіз де, айларды қайта бекітіңіз. Жаңа бағанды оның орнына келесі жылдың үлгісімен қосуға болады.'),
    (N'err.ECR-DOC-0409.migrateLockedMonths', N'en',
     N'The move would change values that submitted or approved months show: {months}. Columns: {columns}. In a year template these values are shared by all months, or another methodology binding gives them, or the new version adds or hides the column; the result is known only after the calculation. Return these months to work, move the documents, then approve the months again. A new column can instead be added with the template of the next year.',
     N'The move would change values that submitted or approved months show: {months}. Columns: {columns}. In a year template these values are shared by all months (there only the formula of a plain total of the months may change), or another methodology binding gives them, or the new version adds or hides the column; the result is known only after the calculation. Return these months to work, move the documents, then approve the months again. A new column can instead be added with the template of the next year.'),
    (N'documents.migrateRefusalLockedMonths', N'en',
     N'The move would change values that submitted or approved months show: in a year template these values are shared by all months, or another methodology binding gives them, or the new version adds or hides the column. The columns are named below. Return the listed months to work, move the documents, then approve the months again. A new column can instead be added with the template of the next year.',
     N'The move would change values that submitted or approved months show: in a year template these values are shared by all months (there only the formula of a plain total of the months may change), or another methodology binding gives them, or the new version adds or hides the column. The columns are named below. Return the listed months to work, move the documents, then approve the months again. A new column can instead be added with the template of the next year.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- DOC:migrate-locked-months -- end of changed texts --
