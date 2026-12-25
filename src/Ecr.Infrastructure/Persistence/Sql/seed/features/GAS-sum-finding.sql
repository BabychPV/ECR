-- GAS:sum-finding -- a sum of the components that is not 100 % is a finding, not a refusal (F146)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'gasComposition.editor.sumEmpty', N'en', N'There is no composition. The version is only marked «No composition»: a calculation that uses it gets no mol % values. Enter the components if they are known.', 1),
    (N'gasComposition.sumNotChecked', N'en', N'Σ is not compared with 100 %: the registry {registry} has no active rule that adds up the components and names the allowed deviation. Ask the administrator of registries to add the rule or to switch it on.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'gasComposition.editor.sumEmpty', N'ru', N'Состава нет. Версия лишь отмечается как «Нет состава»: расчёт, который её использует, не получает значений мол. %. Введите компоненты, если они известны.'),
    (N'gasComposition.editor.sumEmpty', N'kz', N'Құрам жоқ. Нұсқа тек «Құрамы жоқ» деп белгіленеді: оны қолданатын есептеу мол. % мәндерін алмайды. Компоненттер белгілі болса, оларды енгізіңіз.'),
    (N'gasComposition.sumNotChecked', N'ru', N'Σ не сравнивается со 100 %: в справочнике {registry} нет действующего правила, которое складывает компоненты и задаёт допустимое отклонение. Попросите администратора справочников добавить или включить это правило.'),
    (N'gasComposition.sumNotChecked', N'kz', N'Σ 100 %-бен салыстырылмайды: {registry} анықтамалығында компоненттерді қосып, рұқсат етілген ауытқуды беретін қолданыстағы ереже жоқ. Анықтамалықтар әкімшісінен осы ережені қосуды немесе іске қосуды сұраңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- Changed texts: the new value is also in GAS-composition.sql
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'gasComposition.editor.sumOk', N'en',
     N'Within 100 ± 0.5 %',
     N'Within 100 ± {tolerance} %'),
    (N'gasComposition.editor.sumOk', N'ru',
     N'В пределах 100 ± 0.5 %',
     N'В пределах 100 ± {tolerance} %'),
    (N'gasComposition.editor.sumOk', N'kz',
     N'100 ± 0.5 % шегінде',
     N'100 ± {tolerance} % шегінде'),
    (N'gasComposition.editor.sumOff', N'en',
     N'Outside 100 ± 0.5 % by {diff} %',
     N'Σ differs from 100 % by {diff} %, more than the allowed ± {tolerance} % (rule {rule}). The version is only marked: calculations take the mol % as entered, without scaling to 100 %. Check the components against the laboratory result.'),
    (N'gasComposition.editor.sumOff', N'ru',
     N'Вне 100 ± 0.5 % на {diff} %',
     N'Σ отличается от 100 % на {diff} %, больше допустимых ± {tolerance} % (правило {rule}). Версия лишь отмечается: расчёты берут мол. % как введено, без приведения к 100 %. Сверьте компоненты с результатом лаборатории.'),
    (N'gasComposition.editor.sumOff', N'kz',
     N'100 ± 0.5 % шегінен {diff} % тыс',
     N'Σ 100 %-дан {diff} %-ға ерекшеленеді, бұл рұқсат етілген ± {tolerance} %-дан көп ({rule} ережесі). Нұсқа тек белгіленеді: есептеулер мол. % мәндерін 100 %-ға келтірмей, енгізілгендей алады. Компоненттерді зертхана нәтижесімен салыстырыңыз.')
       ) AS v ([Key], Lang, OldVal, NewVal)
OPTION (RECOMPILE);
GO

-- Removed keys: nothing asks for a confirmation and nothing is refused any more
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'gasComposition.editor.acceptDeviation', N'en', N'Save with Σ = {sum} %: I checked the composition. Calculations will use the mol % exactly as entered, without scaling to 100 %.'),
    (N'gasComposition.editor.acceptDeviation', N'ru', N'Сохранить с Σ = {sum} %: я проверил состав. Расчёты возьмут мол. % ровно как введены, без приведения к 100 %.'),
    (N'gasComposition.editor.acceptDeviation', N'kz', N'Σ = {sum} % етіп сақтау: құрамды тексердім. Есептеулер мол. % 100 %-ға келтірмей, енгізілгендей алады.'),
    (N'gasComposition.editor.acceptNoComposition', N'en', N'Save without a composition: the case is marked «No composition», and a calculation that uses it gets no mol % values at all.'),
    (N'gasComposition.editor.acceptNoComposition', N'ru', N'Сохранить без состава: кейс получит отметку «Нет состава», и расчёт, который его использует, не получит ни одного значения мол. %.'),
    (N'gasComposition.editor.acceptNoComposition', N'kz', N'Құрамсыз сақтау: кейс «Құрамы жоқ» белгісін алады, оны қолданатын есептеу бірде-бір мол. % мәнін алмайды.'),
    (N'err.ECR-REG-0422.gasCompositionSumDeviation', N'en', N'Σ mol % = {sum}, outside 100 ± 0.5. Correct the composition or confirm saving it.'),
    (N'err.ECR-REG-0422.gasCompositionSumDeviation', N'ru', N'Σ мол. % = {sum} — вне 100 ± 0.5. Исправьте состав или подтвердите сохранение.'),
    (N'err.ECR-REG-0422.gasCompositionSumDeviation', N'kz', N'Σ мол. % = {sum} — 100 ± 0.5 шегінен тыс. Құрамды түзетіңіз немесе сақтауды растаңыз.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
