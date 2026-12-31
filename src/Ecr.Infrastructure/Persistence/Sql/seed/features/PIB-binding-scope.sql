-- PIB:binding-scope ── ru/kz: a binding belongs to the template and acts in all its documents; a row of one document is not bound ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0422.bindingDocumentRow', N'ru', N'Строка не привязана: её добавили в одном документе, в шаблоне её нет, а привязка действует во всех документах шаблона. Попросите администратора шаблона добавить строку в шаблон или введите числа вручную.'),
    (N'err.ECR-INT-0422.bindingDocumentRow', N'kz', N'Жол байланыстырылмады: ол бір құжатта қосылған, үлгіде жоқ, ал байланыстыру үлгінің барлық құжаттарында әрекет етеді. Үлгі әкімшісінен жолды үлгіге қосуды сұраңыз немесе сандарды қолмен енгізіңіз.'),
    (N'err.ECR-INT-0422.bindingDocumentRow.title', N'ru', N'Строка есть только в одном документе'),
    (N'err.ECR-INT-0422.bindingDocumentRow.title', N'kz', N'Жол тек бір құжатта бар'),
    (N'piBinding.scopeAllDocuments', N'ru', N'Привязка принадлежит шаблону и заполняет эту строку во всех его документах, а не только в открытом. Если числа нужны только в одном документе, отмените и введите их там вручную.'),
    (N'piBinding.scopeAllDocuments', N'kz', N'Байланыстыру үлгіге тиесілі және осы жолды тек ашық құжатта емес, үлгінің барлық құжаттарында толтырады. Сандар бір ғана құжатқа керек болса, бас тартыңыз да, оларды сол құжатта қолмен енгізіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-scope ── кінець секції ──
-- PIB:binding-scope ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0422.bindingDocumentRow', N'en', N'The row was not bound: it was added in one document and is not in the template, and a binding acts in all documents of the template. Ask a template administrator to add the row to the template, or enter the numbers by hand.', 1),
    (N'err.ECR-INT-0422.bindingDocumentRow.title', N'en', N'The row is only in one document', 1),
    (N'piBinding.scopeAllDocuments', N'en', N'The binding belongs to the template and fills this row in all its documents, not only in the one that is open. If only one document needs these numbers, cancel and enter them there by hand.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-scope ── кінець секції ──
-- PIB:binding-year ── removed: a mapping of a table kept once a year is converted to a binding like any other ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'err.ECR-INT-0409.bindingRoutedTable', N'en', N'The table "{table}" routes months to their own periods: binding cells to PI is not supported there yet.'),
    (N'err.ECR-INT-0409.bindingRoutedTable', N'ru', N'Таблица «{table}» распределяет месяцы по своим периодам: привязка ячеек к PI здесь пока не поддерживается.'),
    (N'err.ECR-INT-0409.bindingRoutedTable', N'kz', N'«{table}» кестесі айларды өз кезеңдеріне бөледі: мұнда ұяшықтарды PI-ге байланыстыру әзірге қолдау көрсетілмейді.'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'en', N'Binding to PI is not available for this table'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'ru', N'Привязка к PI недоступна для этой таблицы'),
    (N'err.ECR-INT-0409.bindingRoutedTable.title', N'kz', N'Бұл кесте үшін PI-ге байланыстыру қолжетімсіз')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- PIB:binding-year ── кінець секції ──
-- PIB:binding-year-cells ── ru/kz: cells of a table kept once a year whose column has no month ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piBinding.bindCell', N'ru', N'Привязать «{column}» к PI…'),
    (N'piBinding.bindCell', N'kz', N'«{column}» бағанын PI-ге байланыстыру…'),
    (N'piBinding.yearCellsHint', N'ru', N'Эта таблица ведётся один раз за год, поэтому к PI можно привязать и ячейку без месяца в столбце. Если у строки есть месяц, она получает число этого месяца; если нет — число самого нового месяца с данными. Такое число хранится в первом месяце года: когда этот месяц закрыт, число больше не меняется. Чтобы число бралось за определённый месяц, задайте месяц строке в шаблоне.'),
    (N'piBinding.bindCellMenu', N'ru', N'Привязать ячейку к PI…'),
    (N'piBinding.bindCellMenu', N'kz', N'Ұяшықты PI-ге байланыстыру…'),
    (N'cellSource.yearMonthClosed', N'ru', N'Ячейка не обновлена: в ней одно число за весь год, оно хранится в периоде «{month}», а этот период закрыт. Попросите снова открыть его — следующий сбор данных запишет число из PI.'),
    (N'cellSource.yearMonthClosed', N'kz', N'Ұяшық жаңартылмады: онда бүкіл жылға бір сан тұр, ол «{month}» кезеңінде сақталады, ал бұл кезең жабық. Оны қайта ашуды сұраңыз — деректердің келесі жиналуы PI санын жазады.'),
    (N'piBinding.yearCellsHint', N'kz', N'Бұл кесте жылына бір рет жүргізіледі, сондықтан бағанында айы жоқ ұяшықты да PI-ге байланыстыруға болады. Жолдың айы болса, ол сол айдың санын алады; болмаса — деректері бар ең жаңа айдың санын алады. Мұндай сан жылдың бірінші айында сақталады: сол ай жабылған соң сан енді өзгермейді. Сан белгілі бір айдан алынуы үшін үлгіде жолға ай беріңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-year-cells ── кінець секції ──
-- PIB:binding-year-cells ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piBinding.bindCell', N'en', N'Bind "{column}" to PI…', 1),
    (N'piBinding.yearCellsHint', N'en', N'This table is kept once a year, so a cell whose column has no month can be bound to PI too. A row with a month takes the number of that month; a row without one takes the number of the newest month with data. That number is kept in the first month of the year: once that month is closed, it no longer changes. To take the number of a certain month, give the row a month in the template.', 1),
    (N'piBinding.bindCellMenu', N'en', N'Bind a cell to PI…', 1),
    (N'cellSource.yearMonthClosed', N'en', N'The cell was not updated: it holds one number for the whole year, kept in {month}, and {month} is closed. Ask for {month} to be opened again; the next collection then writes the number of PI.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-year-cells ── кінець секції ──
-- PIB:binding-not-month ── changed texts: what happened, why and what to do; a row counts its cells, not only those of months ──
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'piBinding.boundCount', N'en', N'{bound} of {total} months bound', N'{bound} of {total} {total|cell|cells} bound'),
    (N'piBinding.boundCount', N'ru', N'Привязано месяцев: {bound} из {total}', N'Привязано ячеек: {bound} из {total}'),
    (N'piBinding.boundCount', N'kz', N'Байланысқан айлар: {total} ішінен {bound}', N'Байланысқан ұяшықтар: {total} ішінен {bound}'),
    (N'piBinding.noMonthColumns', N'en', N'The table has no month columns (M1..M12): there is nothing to bind to PI.', N'There is nothing to bind to PI: the table has no month columns (M1..M12) that a PI tag could fill. Add them on the tab "{tab}" in a draft version of the template, or enter the numbers in the document.'),
    (N'piBinding.noMonthColumns', N'ru', N'В таблице нет месячных столбцов (M1..M12): привязывать к PI нечего.', N'Привязать к PI нечего: в таблице нет месячных столбцов (M1..M12), которые мог бы заполнить тег PI. Добавьте их на вкладке «{tab}» в черновике версии шаблона или вводите числа в документе.'),
    (N'piBinding.noMonthColumns', N'kz', N'Кестеде айлық бағандар (M1..M12) жоқ: PI-ге байланыстыратын ештеңе жоқ.', N'PI-ге байланыстыратын ештеңе жоқ: кестеде PI тегі толтыра алатын айлық бағандар (M1..M12) жоқ. Үлгі нұсқасының нобайында «{tab}» қойындысында оларды қосыңыз немесе сандарды құжатта енгізіңіз.'),
    (N'err.ECR-INT-0422.bindingNotMonthColumn', N'en', N'The column "{column}" is not a month column (M1..M12): only month columns can be bound to PI.', N'The column "{column}" was not bound: it has no month, and in this table a PI tag gives one number per month. Bind a month column (M1..M12) or enter the number by hand.'),
    (N'err.ECR-INT-0422.bindingNotMonthColumn', N'ru', N'Столбец «{column}» не месячный (M1..M12): к PI привязываются только месячные столбцы.', N'Столбец «{column}» не привязан: у него нет месяца, а в этой таблице тег PI даёт одно число за месяц. Привяжите месячный столбец (M1..M12) или введите число вручную.'),
    (N'err.ECR-INT-0422.bindingNotMonthColumn', N'kz', N'«{column}» бағаны айлық емес (M1..M12): PI-ге тек айлық бағандар байланыстырылады.', N'«{column}» бағаны байланыстырылмады: оның айы жоқ, ал бұл кестеде PI тегі айына бір сан береді. Айлық бағанды (M1..M12) байланыстырыңыз немесе санды қолмен енгізіңіз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO
-- PIB:binding-not-month ── кінець секції ──
-- PIB:binding-manual-stay ── ru/kz: numbers entered before the cell was bound ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piBinding.manualCellsStay', N'ru', N'Ячеек, где число уже ввёл человек: {count}. Эти числа останутся и будут отмечены как ручные. Чтобы ячейка брала число из источника, очистите её.'),
    (N'piBinding.manualCellsStay', N'kz', N'Санды адам енгізіп қойған ұяшықтар: {count}. Бұл сандар қалады және қолмен енгізілген деп белгіленеді. Ұяшық санды дереккөзден алуы үшін оны тазалаңыз.'),
    (N'cellSource.reasonBeforeBinding', N'ru', N'Введено до привязки ячейки к PI'),
    (N'cellSource.reasonBeforeBinding', N'kz', N'Ұяшық PI-ге байланыстырылғанға дейін енгізілген'),
    (N'cellSource.reasonKeptOnConversion', N'ru', N'Сохранено при замене сопоставления поля привязкой к PI'),
    (N'cellSource.reasonKeptOnConversion', N'kz', N'Өріс сәйкестігі PI байланысымен ауыстырылғанда сақталған'),
    (N'cellSource.emptyComesBack', N'ru', N'Ячейка пуста, а у её источника есть число. Следующая загрузка запишет его сюда, если период не утверждён и не закрыт. Чтобы здесь осталось другое число, введите его.'),
    (N'cellSource.emptyComesBack', N'kz', N'Ұяшық бос, ал оның дереккөзінде сан бар. Кезең бекітілмеген және жабылмаған болса, келесі жүктеу оны осында жазады. Мұнда басқа сан қалуы үшін оны енгізіңіз.'),
    (N'cellSource.emptyStillAsked', N'ru', N'Ячейка пуста: её источник ещё не дал числа. Система спрашивает его снова и запишет число сюда, когда оно придёт, если период не утверждён и не закрыт. Чтобы не ждать, введите число.'),
    (N'cellSource.emptyStillAsked', N'kz', N'Ұяшық бос: оның дереккөзі әлі сан берген жоқ. Жүйе одан қайта сұрайды және кезең бекітілмеген әрі жабылмаған болса, сан келгенде оны осында жазады. Күтпеу үшін санды енгізіңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-manual-stay ── кінець секції ──
-- PIB:binding-manual-stay ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piBinding.manualCellsStay', N'en', N'Cells that already hold a number a person entered: {count}. These numbers stay and are marked as manual. Clear such a cell to take the number from the source.', 1),
    (N'cellSource.reasonBeforeBinding', N'en', N'Entered before the cell was bound to PI', 1),
    (N'cellSource.reasonKeptOnConversion', N'en', N'Kept when the field mapping was replaced by a PI binding', 1),
    (N'cellSource.emptyComesBack', N'en', N'The cell is empty, and its source has a number. The next load writes it here, unless the period is approved or closed. To keep another number here, type it.', 1),
    (N'cellSource.emptyStillAsked', N'en', N'The cell is empty: its source has not given a number yet. The system asks it again and writes the number here when it comes, unless the period is approved or closed. If you do not want to wait, type a number.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-manual-stay ── кінець секції ──
-- PIB:one-writer ── ru/kz: a second machine on a cell is refused ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'err.ECR-INT-0409.cellFilledByFormula', N'ru', N'Столбец «{column}», строку «{rowKey}» уже заполняет формула, а ячейка берёт число только из одного места. Сначала уберите формулу в шаблоне или выберите другую ячейку.'),
    (N'err.ECR-INT-0409.cellFilledByFormula', N'kz', N'«{column}» бағаны, «{rowKey}» жолын формула толтырып тұр, ал ұяшық санды тек бір жерден алады. Алдымен үлгіден формуланы алып тастаңыз немесе басқа ұяшықты таңдаңыз.'),
    (N'err.ECR-INT-0409.columnFilledByFormula', N'ru', N'Столбец «{column}» уже заполняет формула, а ячейка берёт число только из одного места. Выберите другой столбец.'),
    (N'err.ECR-INT-0409.columnFilledByFormula', N'kz', N'«{column}» бағанын формула толтырып тұр, ал ұяшық санды тек бір жерден алады. Басқа бағанды таңдаңыз.'),
    (N'err.ECR-INT-0409.cellFilledByBinding', N'ru', N'Столбец «{column}», строку «{rowKey}» уже заполняет привязка к PI, а ячейка берёт число только из одного места. Сначала удалите привязку или выберите другую ячейку.'),
    (N'err.ECR-INT-0409.cellFilledByBinding', N'kz', N'«{column}» бағаны, «{rowKey}» жолын PI-ге байланыстыру толтырып тұр, ал ұяшық санды тек бір жерден алады. Алдымен байланысты алып тастаңыз немесе басқа ұяшықты таңдаңыз.'),
    (N'err.ECR-INT-0409.cellFilledByMapping', N'ru', N'Столбец «{column}», строку «{rowKey}» уже заполняет сопоставление поля источника, а ячейка берёт число только из одного места. Сопоставление, которое ещё не принесло данных, можно удалить; если данные есть, переведите его на привязку и удалите привязку. Или выберите другую ячейку.'),
    (N'err.ECR-INT-0409.cellFilledByMapping', N'kz', N'«{column}» бағаны, «{rowKey}» жолын дереккөз өрісінің сәйкестендіруі толтырып тұр, ал ұяшық санды тек бір жерден алады. Әлі дерек әкелмеген сәйкестендіруді жоюға болады; дерек болса, оны байланысқа ауыстырып, байланысты жойыңыз. Немесе басқа ұяшықты таңдаңыз.'),
    (N'err.ECR-INT-0409.cellFilledByRowWindow', N'ru', N'Столбец «{column}», строку «{rowKey}» уже заполняют временные окна строк, а ячейка берёт число только из одного места. Выберите другой столбец; временные окна можно удалить, только пока они не принесли ни одного числа.'),
    (N'err.ECR-INT-0409.cellFilledByRowWindow', N'kz', N'«{column}» бағаны, «{rowKey}» жолын жолдардың уақыт терезелері толтырып тұр, ал ұяшық санды тек бір жерден алады. Басқа бағанды таңдаңыз; уақыт терезелерін бірде-бір сан әкелмей тұрғанда ғана жоюға болады.'),
    (N'err.ECR-INT-0409.columnFilledByRowWindow', N'ru', N'Столбец «{column}» уже заполняют временные окна строк, а ячейка берёт число только из одного места. Выберите другой столбец; временные окна можно удалить, только пока они не принесли ни одного числа.'),
    (N'err.ECR-INT-0409.columnFilledByRowWindow', N'kz', N'«{column}» бағанын жолдардың уақыт терезелері толтырып тұр, ал ұяшық санды тек бір жерден алады. Басқа бағанды таңдаңыз; уақыт терезелерін бірде-бір сан әкелмей тұрғанда ғана жоюға болады.'),
    (N'err.ECR-INT-0409.columnFilledByEvents', N'ru', N'Столбец «{column}» уже заполняет сопоставление событий, а ячейка берёт число только из одного места. Сначала уберите столбец из сопоставления событий или выберите другой столбец.'),
    (N'err.ECR-INT-0409.columnFilledByEvents', N'kz', N'«{column}» бағанын оқиғалар сәйкестендіруі толтырып тұр, ал ұяшық санды тек бір жерден алады. Алдымен бағанды оқиғалар сәйкестендіруінен алып тастаңыз немесе басқа бағанды таңдаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:one-writer ── кінець секції ──
-- PIB:one-writer ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'err.ECR-INT-0409.cellFilledByFormula', N'en', N'Column "{column}", row "{rowKey}" is already filled by a formula, and one cell takes its number from one place. Remove the formula in the template first, or choose another cell.', 1),
    (N'err.ECR-INT-0409.columnFilledByFormula', N'en', N'Column "{column}" is already filled by a formula, and one cell takes its number from one place. Choose another column.', 1),
    (N'err.ECR-INT-0409.cellFilledByBinding', N'en', N'Column "{column}", row "{rowKey}" is already filled by a binding to PI, and one cell takes its number from one place. Remove the binding first, or choose another cell.', 1),
    (N'err.ECR-INT-0409.cellFilledByMapping', N'en', N'Column "{column}", row "{rowKey}" is already filled by a mapping of a source field, and one cell takes its number from one place. A mapping that has brought no data yet can be deleted; if it has, convert it to a binding and remove the binding. Or choose another cell.', 1),
    (N'err.ECR-INT-0409.cellFilledByRowWindow', N'en', N'Column "{column}", row "{rowKey}" is already filled by the time windows of the rows, and one cell takes its number from one place. Choose another column; time windows can be deleted only while they have brought no number.', 1),
    (N'err.ECR-INT-0409.columnFilledByRowWindow', N'en', N'Column "{column}" is already filled by the time windows of its rows, and one cell takes its number from one place. Choose another column; time windows can be deleted only while they have brought no number.', 1),
    (N'err.ECR-INT-0409.columnFilledByEvents', N'en', N'Column "{column}" is already filled by an event mapping, and one cell takes its number from one place. Remove the column from the event mapping first, or choose another column.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:one-writer ── кінець секції ──
-- PIB:binding-no-rows ── ru/kz: the PI tab of a table without a row of the template says why nothing can be bound and what to do ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'piBinding.noMonthColumnsAsk', N'ru', N'Привязать к PI нечего: в таблице нет месячных столбцов (M1..M12), которые мог бы заполнить тег PI. Попросите администратора шаблона добавить их в шаблон или вводите числа в документе.'),
    (N'piBinding.noMonthColumnsAsk', N'kz', N'PI-ге байланыстыратын ештеңе жоқ: кестеде PI тегі толтыра алатын айлық бағандар (M1..M12) жоқ. Үлгі әкімшісінен оларды үлгіге қосуды сұраңыз немесе сандарды құжатта енгізіңіз.'),
    (N'piBinding.noTemplateRowsFreeAsk', N'ru', N'Привязать к PI здесь нечего: строки этой таблицы добавляет тот, кто заполняет документ, а привязка принадлежит строке шаблона. Вводите эти числа в документе. Если строки одинаковы во всех документах, попросите администратора шаблона добавить их в шаблон: тогда их можно будет привязать здесь.'),
    (N'piBinding.noTemplateRowsFreeAsk', N'kz', N'Мұнда PI-ге байланыстыратын ештеңе жоқ: бұл кестенің жолдарын құжатты толтыратын адам қосады, ал байланыстыру үлгінің жолына тиесілі. Бұл сандарды құжатта енгізіңіз. Жолдар барлық құжаттарда бірдей болса, үлгі әкімшісінен оларды үлгіге қосуды сұраңыз: сонда оларды осы жерде байланыстыруға болады.'),
    (N'piBinding.noTemplateRowsYetAsk', N'ru', N'Привязать к PI пока нечего: в шаблоне у этой таблицы ещё нет строк, а привязка принадлежит строке шаблона. Попросите администратора шаблона добавить строку в шаблон: тогда её можно будет привязать здесь.'),
    (N'piBinding.noTemplateRowsYetAsk', N'kz', N'Әзірге PI-ге байланыстыратын ештеңе жоқ: үлгіде бұл кестенің жолдары әлі жоқ, ал байланыстыру үлгінің жолына тиесілі. Үлгі әкімшісінен жолды үлгіге қосуды сұраңыз: сонда оны осы жерде байланыстыруға болады.'),
    (N'piBinding.noTemplateRowsFree', N'ru', N'Привязать к PI здесь нечего: строки этой таблицы добавляет тот, кто заполняет документ, а привязка принадлежит строке шаблона. Вводите эти числа в документе. Если строки одинаковы во всех документах, в черновике версии шаблона выберите для таблицы в поле «{setting}» значение «{fixed}» или «{mixed}» и добавьте строки: тогда их можно будет привязать здесь.'),
    (N'piBinding.noTemplateRowsFree', N'kz', N'Мұнда PI-ге байланыстыратын ештеңе жоқ: бұл кестенің жолдарын құжатты толтыратын адам қосады, ал байланыстыру үлгінің жолына тиесілі. Бұл сандарды құжатта енгізіңіз. Жолдар барлық құжаттарда бірдей болса, үлгі нұсқасының нобайында кестенің «{setting}» өрісінде «{fixed}» немесе «{mixed}» мәнін таңдап, жолдарды қосыңыз: сонда оларды осы жерде байланыстыруға болады.'),
    (N'piBinding.noTemplateRowsYet', N'ru', N'Привязать к PI пока нечего: в шаблоне у этой таблицы ещё нет строк, а привязка принадлежит строке шаблона. Добавьте строку на вкладке «{tab}» в черновике версии шаблона: тогда её можно будет привязать здесь.'),
    (N'piBinding.noTemplateRowsYet', N'kz', N'Әзірге PI-ге байланыстыратын ештеңе жоқ: үлгіде бұл кестенің жолдары әлі жоқ, ал байланыстыру үлгінің жолына тиесілі. Үлгі нұсқасының нобайында «{tab}» қойындысында жол қосыңыз: сонда оны осы жерде байланыстыруға болады.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- PIB:binding-no-rows ── кінець секції ──
-- PIB:binding-no-rows ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'piBinding.noMonthColumnsAsk', N'en', N'There is nothing to bind to PI: the table has no month columns (M1..M12) that a PI tag could fill. Ask a template administrator to add them to the template, or enter the numbers in the document.', 1),
    (N'piBinding.noTemplateRowsFreeAsk', N'en', N'There is nothing to bind to PI here: the rows of this table are added by the person who fills in the document, and a binding belongs to a row of the template. Enter these numbers in the document. If the rows are the same in all documents, ask a template administrator to add them to the template; they can then be bound here.', 1),
    (N'piBinding.noTemplateRowsYetAsk', N'en', N'There is nothing to bind to PI yet: this table has no rows in the template, and a binding belongs to a row of the template. Ask a template administrator to add the row to the template; it can then be bound here.', 1),
    (N'piBinding.noTemplateRowsFree', N'en', N'There is nothing to bind to PI here: the rows of this table are added by the person who fills in the document, and a binding belongs to a row of the template. Enter these numbers in the document. If the rows are the same in all documents, choose "{fixed}" or "{mixed}" in the field "{setting}" of the table in a draft version of the template and add the rows; they can then be bound here.', 1),
    (N'piBinding.noTemplateRowsYet', N'en', N'There is nothing to bind to PI yet: this table has no rows in the template, and a binding belongs to a row of the template. Add a row on the tab "{tab}" in a draft version of the template; it can then be bound here.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- PIB:binding-no-rows ── кінець секції ──
