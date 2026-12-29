-- TMPL:row-month -- fx-month-rows-two-numbers: the month of a row in the template editor --
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'rows.month', N'ru', N'Месяц'),
    (N'rows.month', N'kz', N'Ай'),
    (N'rows.monthHint', N'ru', N'Для годовой таблицы, где месяцы стоят в строках: строка и всё, что под ней, относится к этому месяцу. Утверждённый месяц защищает только свои строки'),
    (N'rows.monthHint', N'kz', N'Айлары жолдарда орналасқан жылдық кесте үшін: жол және оның астындағының бәрі осы айға жатады. Бекітілген ай тек өз жолдарын қорғайды'),
    (N'rows.monthNone', N'ru', N'Как у строки выше или все месяцы'),
    (N'rows.monthNone', N'kz', N'Жоғарыдағы жолдағыдай немесе барлық айлар'),
    (N'err.ECR-TMPL-0422.rowMonthInvalid', N'ru', N'Месяц строки {rowKey}: допустимы числа от 1 до 12. Выберите месяц из списка или оставьте поле пустым'),
    (N'err.ECR-TMPL-0422.rowMonthInvalid', N'kz', N'{rowKey} жолының айы: 1-ден 12-ге дейінгі сандар рұқсат етілген. Айды тізімнен таңдаңыз немесе өрісті бос қалдырыңыз'),
    (N'err.ECR-TMPL-0422.rowMonthLayout', N'ru', N'Строке {rowKey} нельзя задать месяц: это возможно только в таблице вида «Отдельный экземпляр на каждый период». Сначала выберите этот вид для таблицы {table} или уберите месяц'),
    (N'err.ECR-TMPL-0422.rowMonthLayout', N'kz', N'{rowKey} жолына ай беруге болмайды: бұл тек «Әр кезеңге жеке дана» түріндегі кестеде мүмкін. Алдымен {table} кестесіне осы түрді таңдаңыз немесе айды алып тастаңыз'),
    (N'err.ECR-TMPL-0422.rowMonthBinding', N'ru', N'Столбец «{columnCode}» нельзя привязать к методологии: таблица «{tableCode}» хранит месяцы в строках, и утверждённый месяц не сохранил бы результат своих строк. Привяжите методологию к таблице с месяцами в столбцах или уберите месяцы строк в новой версии шаблона'),
    (N'err.ECR-TMPL-0422.rowMonthBinding', N'kz', N'«{columnCode}» бағанын әдістемеге байлауға болмайды: «{tableCode}» кестесі айларды жолдарда сақтайды, сондықтан бекітілген ай өз жолдарының нәтижесін сақтай алмас еді. Әдістемені айлары бағандарда орналасқан кестеге байлаңыз немесе үлгінің жаңа нұсқасында жолдардың айларын алып тастаңыз')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'rows.month', N'en', N'Month', 1),
    (N'rows.monthHint', N'en', N'For a year table that holds its months in rows: the row and everything under it belong to this month. An approved month protects its own rows only', 1),
    (N'rows.monthNone', N'en', N'As the row above, or every month', 1),
    (N'err.ECR-TMPL-0422.rowMonthInvalid', N'en', N'Month of row {rowKey}: numbers from 1 to 12 are allowed. Choose a month from the list or leave the field empty', 1),
    (N'err.ECR-TMPL-0422.rowMonthLayout', N'en', N'Row {rowKey} cannot get a month: only a table of the layout "Separate instance per period" allows it. First choose this layout for table {table}, or remove the month', 1),
    (N'err.ECR-TMPL-0422.rowMonthBinding', N'en', N'Column "{columnCode}" cannot be bound to a methodology: table "{tableCode}" holds its months in rows, and an approved month could not keep the results of its rows. Bind the methodology to a table with months in columns, or remove the months of the rows in a new version of the template', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
