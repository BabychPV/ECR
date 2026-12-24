-- TMPL:row-month -- fx-month-rows-two-numbers: the month of a row in the template editor, and the job that records it once --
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
    (N'err.ECR-TMPL-0422.rowMonthNotYet', N'ru', N'Строке {rowKey} пока нельзя задать месяц: эта версия системы ещё не поддерживает месяцы в строках. Уберите месяц и сохраните ещё раз'),
    (N'err.ECR-TMPL-0422.rowMonthNotYet', N'kz', N'{rowKey} жолына әзірге ай беруге болмайды: жүйенің бұл нұсқасы жолдардағы айларды әлі қолдамайды. Айды алып тастап, қайта сақтаңыз'),
    (N'jobs.kind.rowMonthFill', N'ru', N'Месяцы строк в годовых таблицах'),
    (N'jobs.kind.rowMonthFill', N'kz', N'Жылдық кестелердегі жолдардың айлары')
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
    (N'err.ECR-TMPL-0422.rowMonthNotYet', N'en', N'Row {rowKey} cannot get a month yet: this version of the system does not support months in rows. Remove the month and save again', 1),
    (N'jobs.kind.rowMonthFill', N'en', N'Record the months of rows in year tables', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
