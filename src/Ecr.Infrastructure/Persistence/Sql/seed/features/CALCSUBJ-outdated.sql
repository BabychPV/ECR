-- CALCSUBJ:outdated ── ru/kz: sync-months-outside-project (AC-D) — months outside every linked project, outdated numbers ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'flaring.changeNotCalculatedHint', N'ru', N'Исходные данные за {period} изменились после расчёта, поэтому показанные числа устарели. Изменение ещё не рассчитано: обычно это значит, что окно проекта закрыто или проект в архиве. Система рассчитает месяц сама при первой синхронизации с открытым окном. Продлить окно может администратор.'),
    (N'flaring.changeNotCalculatedHint', N'kz', N'{period} бастапқы деректері есептелгеннен кейін өзгерді, сондықтан көрсетілген сандар ескірген. Өзгеріс әлі есептелмеген: әдетте бұл жоба терезесі жабық немесе жоба мұрағатта дегенді білдіреді. Терезе ашық кездегі алғашқы синхрондауда жүйе айды өзі есептейді. Терезені әкімші ұзарта алады.'),
    (N'flaring.changeNotCalculatedApprove', N'ru', N'Исходные данные изменились, а изменение ещё не рассчитано: обычно это значит, что окно проекта закрыто. Система рассчитает месяц сама, когда окно снова откроется; утвердите его после этого. Продлить окно может администратор.'),
    (N'flaring.changeNotCalculatedApprove', N'kz', N'Бастапқы деректер өзгерді, ал өзгеріс әлі есептелмеген: әдетте бұл жоба терезесі жабық дегенді білдіреді. Терезе қайта ашылғанда жүйе айды өзі есептейді; содан кейін бекітіңіз. Терезені әкімші ұзарта алады.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveChangeNotCalculated', N'ru', N'Период {periodKey} расчёта {code} нельзя утвердить: исходные данные изменились, а изменение ещё не рассчитано. Обычно это значит, что окно проекта закрыто. Система рассчитает месяц сама, когда окно снова откроется; утвердите его после этого. Продлить окно может администратор.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveChangeNotCalculated', N'kz', N'{code} есебінің {periodKey} кезеңін бекітуге болмайды: бастапқы деректер өзгерді, ал өзгеріс әлі есептелмеген. Әдетте бұл жоба терезесі жабық дегенді білдіреді. Терезе қайта ашылғанда жүйе айды өзі есептейді; содан кейін бекітіңіз. Терезені әкімші ұзарта алады.'),
    (N'flaring.outdated', N'ru', N'Данные устарели'),
    (N'flaring.outdated', N'kz', N'Деректер ескірген'),
    (N'flaring.outsideNoResultHint', N'ru', N'{period} не относится ни к одному связанному проекту, поэтому не рассчитывается. Чтобы рассчитать месяц, свяжите проект, даты которого его охватывают.'),
    (N'flaring.outsideNoResultHint', N'kz', N'{period} байланыстырылған жобалардың ешқайсысына жатпайды, сондықтан есептелмейді. Айды есептеу үшін күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.outsideOutdatedHint', N'ru', N'{period} не относится ни к одному связанному проекту, а его данные или методология изменились, или последний расчёт не удался. Показанные числа устарели и не пересчитываются. Чтобы рассчитать месяц заново, свяжите в настройках расчёта проект, даты которого его охватывают.'),
    (N'flaring.outsideOutdatedHint', N'kz', N'{period} байланыстырылған жобалардың ешқайсысына жатпайды, ал оның деректері немесе әдістемесі өзгерген, не соңғы есеп сәтсіз аяқталған. Көрсетілген сандар ескірген және қайта есептелмейді. Айды қайта есептеу үшін есеп баптауларында күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.outsideRecalculate', N'ru', N'Месяц не относится ни к одному связанному проекту и не рассчитывается. Сначала свяжите проект, даты которого его охватывают.'),
    (N'flaring.outsideRecalculate', N'kz', N'Ай байланыстырылған жобалардың ешқайсысына жатпайды және есептелмейді. Алдымен күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.outsideApprove', N'ru', N'Числа устарели: месяц не относится ни к одному связанному проекту. Утвердить их нельзя. Сначала свяжите проект, даты которого его охватывают.'),
    (N'flaring.outsideApprove', N'kz', N'Сандар ескірген: ай байланыстырылған жобалардың ешқайсысына жатпайды. Оларды бекітуге болмайды. Алдымен күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'flaring.lastRunFailedApprovedHint', N'ru', N'{period} утверждён с числами более раннего расчёта: последний расчёт до утверждения не удался. Чтобы рассчитать заново, сначала верните месяц в работу.'),
    (N'flaring.lastRunFailedApprovedHint', N'kz', N'{period} ертерек есептің сандарымен бекітілген: бекітуге дейінгі соңғы есеп сәтсіз аяқталған. Қайта есептеу үшін алдымен айды жұмысқа қайтарыңыз.'),
    (N'flaring.lastRunFailedApprove', N'ru', N'Последний расчёт не удался, числа устарели. Сначала пересчитайте период, затем утвердите.'),
    (N'flaring.lastRunFailedApprove', N'kz', N'Соңғы есеп сәтсіз аяқталды, сандар ескірген. Алдымен кезеңді қайта есептеңіз, содан кейін бекітіңіз.'),
    (N'flaring.rejected.noMethodologyRule', N'ru', N'Строке не подошло ни одно правило методологии. Проверьте правила в настройках расчёта.'),
    (N'flaring.rejected.noMethodologyRule', N'kz', N'Жолға әдістеме ережелерінің ешқайсысы сәйкес келмеді. Есеп баптауларындағы ережелерді тексеріңіз.'),
    (N'extcalc.recv.outsideMonths', N'ru', N'Месяцы вне проектов: {months}'),
    (N'extcalc.recv.outsideMonths', N'kz', N'Жобалардан тыс айлар: {months}'),
    (N'err.ECR-CALC-0409.calcSubjectMonthOutsideProjects', N'ru', N'Месяц {periodKey} расчёта {code} не относится ни к одному связанному проекту и не рассчитывается. Свяжите проект, даты которого охватывают этот месяц.'),
    (N'err.ECR-CALC-0409.calcSubjectMonthOutsideProjects', N'kz', N'{code} есебінің {periodKey} айы байланыстырылған жобалардың ешқайсысына жатпайды және есептелмейді. Күндері осы айды қамтитын жобаны байланыстырыңыз.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveOutsideProjects', N'ru', N'Период {periodKey} расчёта {code} нельзя утвердить: он не относится ни к одному связанному проекту, и его числа устарели. Сначала свяжите проект, даты которого его охватывают.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveOutsideProjects', N'kz', N'{code} есебінің {periodKey} кезеңін бекітуге болмайды: ол байланыстырылған жобалардың ешқайсысына жатпайды және сандары ескірген. Алдымен күндері оны қамтитын жобаны байланыстырыңыз.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveLastRunFailed', N'ru', N'Период {periodKey} расчёта {code} нельзя утвердить: последний расчёт не удался, и числа устарели. Сначала пересчитайте период.'),
    (N'err.ECR-CALC-0409.calcSubjectApproveLastRunFailed', N'kz', N'{code} есебінің {periodKey} кезеңін бекітуге болмайды: соңғы есеп сәтсіз аяқталды және сандар ескірген. Алдымен кезеңді қайта есептеңіз.'),
    (N'consistency.rule.CALC_SUBJECT_FAILED_AFTER_CURRENT', N'ru', N'Числа расчёта старше последнего неудачного прогона'),
    (N'consistency.rule.CALC_SUBJECT_FAILED_AFTER_CURRENT', N'kz', N'Есеп сандары соңғы сәтсіз іске қосылымнан ескі'),
    (N'consistency.finding.CALC_SUBJECT_FAILED_AFTER_CURRENT', N'ru', N'Субъект расчёта {subjectId}, период {period}: прогон {runId} не удался, показанные числа — из более раннего ({detail}). Устраните причину и пересчитайте период.'),
    (N'consistency.finding.CALC_SUBJECT_FAILED_AFTER_CURRENT', N'kz', N'{subjectId} есептеу субъектісі, {period} кезеңі: {runId} іске қосылымы сәтсіз аяқталды, көрсетілген сандар ертерек іске қосылымнан ({detail}). Себебін жойып, кезеңді қайта есептеңіз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:outdated ── кінець секції ──

-- CALCSUBJ:outdated ── en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'flaring.changeNotCalculatedHint', N'en', N'The source data of {period} changed after its numbers were calculated, so the numbers shown are out of date. The change is not calculated yet, usually because the project window is closed or the project is archived. The system calculates the month by itself at the first synchronization with the window open. An administrator can extend the window.', 1),
    (N'flaring.changeNotCalculatedApprove', N'en', N'The source data changed and the change is not calculated yet, usually because the project window is closed. The system calculates the month by itself when the window is open again; approve it after that. An administrator can extend the window.', 1),
    (N'err.ECR-CALC-0409.calcSubjectApproveChangeNotCalculated', N'en', N'Period {periodKey} of calculation {code} cannot be approved: its source data changed and the change is not calculated yet, usually because the project window is closed. The system calculates the month by itself when the window is open again; approve it after that. An administrator can extend the window.', 1),
    (N'flaring.outdated', N'en', N'Out of date', 1),
    (N'flaring.outsideNoResultHint', N'en', N'{period} belongs to no linked project, so it is not calculated. To calculate it, link a project whose dates cover it.', 1),
    (N'flaring.outsideOutdatedHint', N'en', N'{period} belongs to no linked project, and its data or methodology changed, or its last run failed. The numbers shown are out of date and are not recalculated. To calculate it again, link a project whose dates cover it in the calculation settings.', 1),
    (N'flaring.outsideRecalculate', N'en', N'The month belongs to no linked project and is not calculated. Link a project whose dates cover it first.', 1),
    (N'flaring.outsideApprove', N'en', N'The numbers are out of date: the month belongs to no linked project. They cannot be approved. Link a project whose dates cover it first.', 1),
    (N'flaring.lastRunFailedApprovedHint', N'en', N'{period} was approved with the numbers of an earlier calculation: the last calculation before the approval failed. To calculate it again, first return the month to work.', 1),
    (N'flaring.lastRunFailedApprove', N'en', N'The last run failed, so the numbers are out of date. Recalculate the period first, then approve.', 1),
    (N'flaring.rejected.noMethodologyRule', N'en', N'No methodology rule matches the row. Check the rules in the calculation settings.', 1),
    (N'extcalc.recv.outsideMonths', N'en', N'Months outside projects: {months}', 1),
    (N'err.ECR-CALC-0409.calcSubjectMonthOutsideProjects', N'en', N'Month {periodKey} of calculation {code} belongs to no linked project and is not calculated. Link a project whose dates cover this month.', 1),
    (N'err.ECR-CALC-0409.calcSubjectApproveOutsideProjects', N'en', N'Period {periodKey} of calculation {code} cannot be approved: it belongs to no linked project and its numbers are out of date. Link a project whose dates cover it first.', 1),
    (N'err.ECR-CALC-0409.calcSubjectApproveLastRunFailed', N'en', N'Period {periodKey} of calculation {code} cannot be approved: its last run failed and the numbers are out of date. Recalculate the period first.', 1),
    (N'consistency.rule.CALC_SUBJECT_FAILED_AFTER_CURRENT', N'en', N'Calculated numbers are older than the last failed run', 1),
    (N'consistency.finding.CALC_SUBJECT_FAILED_AFTER_CURRENT', N'en', N'Calculation subject {subjectId}, period {period}: run {runId} failed, the numbers shown come from an earlier one ({detail}). Fix the cause and recalculate the period.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- CALCSUBJ:outdated ── кінець секції ──
