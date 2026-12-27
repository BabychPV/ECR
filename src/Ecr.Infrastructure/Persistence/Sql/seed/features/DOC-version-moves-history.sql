-- DOC:version-moves-history -- F191: "History" of a document names the moves of its project to other versions of the template.
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'workflow.versionMoves', N'en', N'Moves to another template version', 1),
    (N'workflow.versionMove', N'en', N'Version {from} → {to}', 1),
    (N'workflow.versionMoveWhole', N'en', N'whole project', 1),
    (N'workflow.versionMoveFrom', N'en', N'from {period}', 1),
    (N'workflow.versionMoveTyped', N'en', N'In the documents of this project there were numbers people typed that the next load of a source may replace: after the move the system no longer knew that a person had typed them. Look at the columns below in this document. If a number you typed is still there, write it down, clear the cell and type the number again before the next load. If the cell does not take a number, ask the person who maintains the template to allow manual values for it. If the number has changed, the history of the cell shows what you typed. A submitted or approved period has first to be returned to work.', 1),
    (N'workflow.versionMoveTypedOmitted', N'en', N'Not all columns are named here: there were too many of them, or it is not known whether you may see them. For the full list ask an administrator: Audit trail, Security events, the entry about this move.', 1),
    (N'workflow.versionMovesOlder', N'en', N'The project has older moves that are not shown here. To see them, ask an administrator: they are in the audit trail.', 1),
    (N'audit.entityLabel.Project.VersionMove', N'en', N'Move of a project to another template version', 1),
    (N'audit.operationLabel.VersionMoved', N'en', N'Moved to another template version', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'workflow.versionMoves', N'ru', N'Переносы на другую версию шаблона'),
    (N'workflow.versionMoves', N'kz', N'Үлгінің басқа нұсқасына көшірулер'),
    (N'workflow.versionMove', N'ru', N'Версия {from} → {to}'),
    (N'workflow.versionMove', N'kz', N'Нұсқа {from} → {to}'),
    (N'workflow.versionMoveWhole', N'ru', N'весь проект'),
    (N'workflow.versionMoveWhole', N'kz', N'бүкіл жоба'),
    (N'workflow.versionMoveFrom', N'ru', N'начиная с периода: {period}'),
    (N'workflow.versionMoveFrom', N'kz', N'мына кезеңнен бастап: {period}'),
    (N'workflow.versionMoveTyped', N'ru', N'В документах этого проекта были введённые людьми числа, которые следующая загрузка из источника может заменить: после переноса система уже не знала, что их ввёл человек. Проверьте в этом документе колонки ниже. Если введённое вами число ещё на месте, выпишите его, очистите ячейку и введите число снова до следующей загрузки. Если ячейка не принимает число, попросите того, кто ведёт шаблон, разрешить для неё ручные значения. Если число изменилось, введённое вами видно в истории ячейки. Поданный или утверждённый период сначала верните в работу.'),
    (N'workflow.versionMoveTyped', N'kz', N'Осы жобаның құжаттарында адамдар енгізген, дереккөзден келесі жүктеу ауыстыруы мүмкін сандар болды: көшіруден кейін жүйе оларды адам енгізгенін білмеді. Осы құжаттағы төмендегі бағандарды тексеріңіз. Сіз енгізген сан әлі орнында болса, оны жазып алып, ұяшықты тазалап, келесі жүктеуге дейін санды қайта енгізіңіз. Ұяшық санды қабылдамаса, үлгіні жүргізетін адамнан оған қолмен енгізілетін мәндерге рұқсат беруді сұраңыз. Сан өзгерген болса, сіз енгізген сан ұяшық тарихында көрінеді. Тапсырылған немесе бекітілген кезеңді алдымен жұмысқа қайтарыңыз.'),
    (N'workflow.versionMoveTypedOmitted', N'ru', N'Здесь названы не все колонки: их было слишком много или неизвестно, можно ли вам их видеть. Полный список попросите у администратора: Журнал изменений, События безопасности, запись об этом переносе.'),
    (N'workflow.versionMoveTypedOmitted', N'kz', N'Мұнда бағандардың бәрі аталмаған: олар тым көп болды немесе оларды көруіңізге бола ма, белгісіз. Толық тізімді әкімшіден сұраңыз: Өзгерістер журналы, Қауіпсіздік оқиғалары, осы көшіру туралы жазба.'),
    (N'workflow.versionMovesOlder', N'ru', N'У проекта есть более ранние переносы, здесь они не показаны. Чтобы увидеть их, обратитесь к администратору: они есть в журнале изменений.'),
    (N'workflow.versionMovesOlder', N'kz', N'Жобаның мұнда көрсетілмеген бұрынғы көшірулері бар. Оларды көру үшін әкімшіге жүгініңіз: олар өзгерістер журналында бар.'),
    (N'audit.entityLabel.Project.VersionMove', N'ru', N'Перенос проекта на другую версию шаблона'),
    (N'audit.entityLabel.Project.VersionMove', N'kz', N'Жобаны үлгінің басқа нұсқасына көшіру'),
    (N'audit.operationLabel.VersionMoved', N'ru', N'Перенесён на другую версию шаблона'),
    (N'audit.operationLabel.VersionMoved', N'kz', N'Үлгінің басқа нұсқасына көшірілді')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
