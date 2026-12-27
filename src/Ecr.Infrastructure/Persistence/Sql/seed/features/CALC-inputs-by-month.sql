-- CALC:inputs-by-month -- ru/kz: one value is asked for an input that is kept by month, in a period of several months --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'document.calcIssues.inputsByMonth.title', N'ru', N'{rows}: не рассчитано, методология просит одно значение для данных по месяцам'),
    (N'document.calcIssues.inputsByMonth.title', N'kz', N'{rows}: есептелмеді, әдістеме айлар бойынша деректерге бір мән сұрайды'),
    (N'document.inputsByMonthRows.group', N'ru', N'{table} — {rows}: методология просит одно значение для данных по месяцам'),
    (N'document.inputsByMonthRows.group', N'kz', N'{table} — {rows}: әдістеме айлар бойынша деректерге бір мән сұрайды'),
    (N'document.inputsByMonthRows.hint', N'ru', N'Методология просит одно значение, а таблица хранит его по месяцам, и в этом периоде их несколько, поэтому результата нет. Заполнять ничего не нужно: попросите автора методологии указать, как брать месяцы, например их сумму.'),
    (N'document.inputsByMonthRows.hint', N'kz', N'Әдістеме бір мән сұрайды, ал кесте оны айлар бойынша сақтайды және бұл кезеңде бірнеше ай бар, сондықтан нәтиже жоқ. Ештеңе толтырудың қажеті жоқ: әдістеме авторынан айларды қалай алу керегін көрсетуді сұраңыз, мысалы олардың қосындысын.'),
    (N'inspector.issues.calc.inputsByMonth.problem', N'ru', N'Строки не рассчитаны: методология просит одно значение для данных по месяцам'),
    (N'inspector.issues.calc.inputsByMonth.problem', N'kz', N'Жолдар есептелмеді: әдістеме айлар бойынша деректерге бір мән сұрайды'),
    (N'inspector.issues.calc.inputsByMonth.why', N'ru', N'Методология просит одно значение, а таблица хранит его по месяцам, и в этом периоде их несколько, поэтому результата нет. Заполнять ничего не нужно: попросите автора методологии указать, как брать месяцы, например их сумму.'),
    (N'inspector.issues.calc.inputsByMonth.why', N'kz', N'Әдістеме бір мән сұрайды, ал кесте оны айлар бойынша сақтайды және бұл кезеңде бірнеше ай бар, сондықтан нәтиже жоқ. Ештеңе толтырудың қажеті жоқ: әдістеме авторынан айларды қалай алу керегін көрсетуді сұраңыз, мысалы олардың қосындысын.'),
    (N'inspector.issues.calc.inputsByMonth.whyColumns', N'ru', N'Методология просит одно значение, а таблица хранит его по месяцам, и в этом периоде их несколько, поэтому результата нет. Заполнять ничего не нужно: попросите автора методологии указать, как брать месяцы, например их сумму. Столбцы: {columns}.'),
    (N'inspector.issues.calc.inputsByMonth.whyColumns', N'kz', N'Әдістеме бір мән сұрайды, ал кесте оны айлар бойынша сақтайды және бұл кезеңде бірнеше ай бар, сондықтан нәтиже жоқ. Ештеңе толтырудың қажеті жоқ: әдістеме авторынан айларды қалай алу керегін көрсетуді сұраңыз, мысалы олардың қосындысын. Бағандар: {columns}.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- CALC:inputs-by-month -- en --
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'document.calcIssues.inputsByMonth.title', N'en', N'{rows} not calculated: one value is asked for data kept by month', 1),
    (N'document.inputsByMonthRows.group', N'en', N'{table} — {rows}: one value is asked for data kept by month', 1),
    (N'document.inputsByMonthRows.hint', N'en', N'The methodology asks for one value, but the table keeps one for each month and this period has several months, so there is no result. There is nothing to fill in: ask the author of the methodology to say how the months are taken, for example as their sum.', 1),
    (N'inspector.issues.calc.inputsByMonth.problem', N'en', N'Rows not calculated: one value is asked for data kept by month', 1),
    (N'inspector.issues.calc.inputsByMonth.why', N'en', N'The methodology asks for one value, but the table keeps one for each month and this period has several months, so there is no result. There is nothing to fill in: ask the author of the methodology to say how the months are taken, for example as their sum.', 1),
    (N'inspector.issues.calc.inputsByMonth.whyColumns', N'en', N'The methodology asks for one value, but the table keeps one for each month and this period has several months, so there is no result. There is nothing to fill in: ask the author of the methodology to say how the months are taken, for example as their sum. Columns: {columns}.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
