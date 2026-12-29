-- PIB-ask-who-binds ── ru/kz ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piBinding.askWhoBinds', N'ru', N'У вас нет права привязывать ячейки к PI. Когда строки появятся, попросите администратора, который управляет источниками сбора, привязать их.'),
    (N'piBinding.askWhoBinds', N'kz', N'Сізде ұяшықтарды PI-ге байланыстыру құқығы жоқ. Жолдар пайда болғанда, оларды байланыстыруды жинау көздерін басқаратын әкімшіден сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB-ask-who-binds ── end of section ──
-- PIB-ask-who-binds ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piBinding.askWhoBinds', N'en', N'You have no right to bind cells to PI. When the rows are there, ask an administrator who manages the collection sources to bind them.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB-ask-who-binds ── end of section ──
-- PIB-ask-who-binds ── changed texts ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'piBinding.noTemplateRowsFree', N'en', N'There is nothing to bind to PI here: the rows of this table are added by the person who fills in the document, and a binding belongs to a row of the template. Enter these numbers in the document. If the rows are the same in all documents, choose "{fixed}" or "{mixed}" in the field "{setting}" of the table in a draft version of the template, add the rows and bind them here.', N'There is nothing to bind to PI here: the rows of this table are added by the person who fills in the document, and a binding belongs to a row of the template. Enter these numbers in the document. If the rows are the same in all documents, choose "{fixed}" or "{mixed}" in the field "{setting}" of the table in a draft version of the template and add the rows; they can then be bound here.'),
    (N'piBinding.noTemplateRowsFree', N'ru', N'Привязать к PI здесь нечего: строки этой таблицы добавляет тот, кто заполняет документ, а привязка принадлежит строке шаблона. Вводите эти числа в документе. Если строки одинаковы во всех документах, в черновике версии шаблона выберите для таблицы в поле «{setting}» значение «{fixed}» или «{mixed}», добавьте строки и привяжите их здесь.', N'Привязать к PI здесь нечего: строки этой таблицы добавляет тот, кто заполняет документ, а привязка принадлежит строке шаблона. Вводите эти числа в документе. Если строки одинаковы во всех документах, в черновике версии шаблона выберите для таблицы в поле «{setting}» значение «{fixed}» или «{mixed}» и добавьте строки: тогда их можно будет привязать здесь.'),
    (N'piBinding.noTemplateRowsFree', N'kz', N'Мұнда PI-ге байланыстыратын ештеңе жоқ: бұл кестенің жолдарын құжатты толтыратын адам қосады, ал байланыстыру үлгінің жолына тиесілі. Бұл сандарды құжатта енгізіңіз. Жолдар барлық құжаттарда бірдей болса, үлгі нұсқасының нобайында кестенің «{setting}» өрісінде «{fixed}» немесе «{mixed}» мәнін таңдап, жолдарды қосыңыз да, оларды осы жерде байланыстырыңыз.', N'Мұнда PI-ге байланыстыратын ештеңе жоқ: бұл кестенің жолдарын құжатты толтыратын адам қосады, ал байланыстыру үлгінің жолына тиесілі. Бұл сандарды құжатта енгізіңіз. Жолдар барлық құжаттарда бірдей болса, үлгі нұсқасының нобайында кестенің «{setting}» өрісінде «{fixed}» немесе «{mixed}» мәнін таңдап, жолдарды қосыңыз: сонда оларды осы жерде байланыстыруға болады.'),
    (N'piBinding.noTemplateRowsYet', N'en', N'There is nothing to bind to PI yet: this table has no rows in the template, and a binding belongs to a row of the template. Add a row on the tab "{tab}" in a draft version of the template and bind it here.', N'There is nothing to bind to PI yet: this table has no rows in the template, and a binding belongs to a row of the template. Add a row on the tab "{tab}" in a draft version of the template; it can then be bound here.'),
    (N'piBinding.noTemplateRowsYet', N'ru', N'Привязать к PI пока нечего: в шаблоне у этой таблицы ещё нет строк, а привязка принадлежит строке шаблона. Добавьте строку на вкладке «{tab}» в черновике версии шаблона и привяжите её здесь.', N'Привязать к PI пока нечего: в шаблоне у этой таблицы ещё нет строк, а привязка принадлежит строке шаблона. Добавьте строку на вкладке «{tab}» в черновике версии шаблона: тогда её можно будет привязать здесь.'),
    (N'piBinding.noTemplateRowsYet', N'kz', N'Әзірге PI-ге байланыстыратын ештеңе жоқ: үлгіде бұл кестенің жолдары әлі жоқ, ал байланыстыру үлгінің жолына тиесілі. Үлгі нұсқасының нобайында «{tab}» қойындысында жол қосып, оны осы жерде байланыстырыңыз.', N'Әзірге PI-ге байланыстыратын ештеңе жоқ: үлгіде бұл кестенің жолдары әлі жоқ, ал байланыстыру үлгінің жолына тиесілі. Үлгі нұсқасының нобайында «{tab}» қойындысында жол қосыңыз: сонда оны осы жерде байланыстыруға болады.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB-ask-who-binds ── end of section ──
