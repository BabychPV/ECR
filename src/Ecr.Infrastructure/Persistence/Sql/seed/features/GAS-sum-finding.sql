-- GAS:sum-finding -- a sum of the components that is not 100 % is a finding, not a refusal (F146)
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'gasComposition.editor.sumEmpty', N'en', N'There is no composition. The version is only marked «No composition»: a calculation that uses it gets no mol % values. Enter the components if they are known.', 1),
    (N'gasComposition.sumNotChecked', N'en', N'Σ is not compared with 100 %: the registry {registry} has no active rule that adds up the components and names the allowed deviation. Ask the administrator of registries to add the rule or to switch it on.', 1),
    (N'registries.rules.fromParameters', N'en', N'The system writes this condition itself: the sum of {field} in {child} must be {target} ± the allowed deviation. Change the number in the field «Allowed deviation»; the condition is written anew when the registry is published. For another condition switch this rule off and add a new one.', 1),
    (N'registries.rules.tolerance', N'en', N'Allowed deviation', 1),
    (N'registries.rules.badTolerance', N'en', N'Enter a number, zero or more, for example 0.5.', 1),
    (N'registries.rules.incompleteBelow', N'en', N'Probably incomplete below', 1),
    (N'registries.rules.incompleteBelowHint', N'en', N'A sum below this number is marked as probably incomplete on the page «Gas composition»; nothing is refused because of it. If the field is empty, 90 is used.', 1),
    (N'registries.rules.badIncompleteBelow', N'en', N'Enter a number above 0 and below {target}, or leave the field empty.', 1),
    (N'registries.rules.codeRequired', N'en', N'Enter the code of the rule.', 1),
    (N'registries.rules.message', N'en', N'Message', 1),
    (N'registries.rules.messageHint', N'en', N'The person whose entry breaks the rule sees this text. Say what is wrong and what to do, for example: «The volume is negative. Enter zero or a larger number.»', 1),
    (N'registries.rules.messageRequired', N'en', N'Write what is wrong and what to do: without a message the person is not told why the entry does not fit.', 1),
    (N'registries.rules.sumOpen', N'en', N'Nothing can be saved while «Sum of the parts» is open, because its values are not in the rule yet: {rules}. On the «Rules» tab press «Use this sum» or «Cancel».', 1),
    (N'registries.rules.fromParametersRead', N'en', N'The system writes this condition itself: the sum of {field} in {child} must be {target} ± the allowed deviation.', 1),
    (N'registries.rules.lostParametersRead', N'en', N'This condition adds up the parts of an entry, but what it was made from is lost, so checks that need the allowed deviation do not see the rule. Ask the administrator of registries to set it again.', 1),
    (N'err.ECR-REG-0422.sumRuleParametersMissing', N'en', N'Rule {ruleCode} is not saved: the system writes its condition from what it adds up, and the condition was changed without that. Copy your text, load the page again and use «Allowed deviation» or «Sum of the parts». For another condition switch this rule off and add a new one.', 1),
    (N'gasComposition.sumBadTolerance', N'en', N'Σ is not compared with 100 %: the allowed deviation in the rule {rule} of the registry {registry} is not a number. Ask the administrator of registries to correct it on the «Rules» tab of that registry.', 1),
    (N'registries.rules.lostParameters', N'en', N'This condition adds up the parts of an entry, but what it was made from is lost, so checks that need the allowed deviation do not see the rule. Press «Sum of the parts» and choose again what is added up.', 1),
    (N'registries.rules.chooseSum', N'en', N'Sum of the parts', 1),
    (N'registries.rules.setSum', N'en', N'Use this sum', 1),
    (N'registries.rules.child', N'en', N'Registry of the parts', 1),
    (N'registries.rules.childField', N'en', N'Field to add up', 1),
    (N'registries.rules.target', N'en', N'Sum must be', 1),
    (N'registries.rules.sumHint', N'en', N'The system writes the condition from these values when the registry is published; it replaces the condition the rule has now.', 1),
    (N'registries.rules.noParts', N'en', N'There is nothing to add up', 1),
    (N'registries.rules.noPartsHint', N'en', N'No registry is a part of this one. Add to the other registry a field that points here and is marked as a composition.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'gasComposition.editor.sumEmpty', N'ru', N'Состава нет. Версия лишь отмечается как «Нет состава»: расчёт, который её использует, не получает значений мол. %. Введите компоненты, если они известны.'),
    (N'gasComposition.editor.sumEmpty', N'kz', N'Құрам жоқ. Нұсқа тек «Құрамы жоқ» деп белгіленеді: оны қолданатын есептеу мол. % мәндерін алмайды. Компоненттер белгілі болса, оларды енгізіңіз.'),
    (N'gasComposition.sumNotChecked', N'ru', N'Σ не сравнивается со 100 %: в справочнике {registry} нет действующего правила, которое складывает компоненты и задаёт допустимое отклонение. Попросите администратора справочников добавить или включить это правило.'),
    (N'gasComposition.sumNotChecked', N'kz', N'Σ 100 %-бен салыстырылмайды: {registry} анықтамалығында компоненттерді қосып, рұқсат етілген ауытқуды беретін қолданыстағы ереже жоқ. Анықтамалықтар әкімшісінен осы ережені қосуды немесе іске қосуды сұраңыз.'),
    (N'registries.rules.fromParameters', N'ru', N'Это условие система пишет сама: сумма {field} в {child} должна быть {target} ± допустимое отклонение. Число меняется в поле «Допустимое отклонение»; условие перепишется при публикации справочника. Если нужно другое условие, отключите это правило и добавьте новое.'),
    (N'registries.rules.fromParameters', N'kz', N'Бұл шартты жүйе өзі жазады: {child} ішіндегі {field} қосындысы {target} ± рұқсат етілген ауытқу болуы керек. Санды «Рұқсат етілген ауытқу» өрісінде өзгертіңіз; шарт анықтамалық жарияланғанда қайта жазылады. Басқа шарт керек болса, бұл ережені өшіріп, жаңасын қосыңыз.'),
    (N'registries.rules.tolerance', N'ru', N'Допустимое отклонение'),
    (N'registries.rules.tolerance', N'kz', N'Рұқсат етілген ауытқу'),
    (N'registries.rules.badTolerance', N'ru', N'Введите число, ноль или больше, например 0.5.'),
    (N'registries.rules.badTolerance', N'kz', N'Нөл немесе одан үлкен сан енгізіңіз, мысалы 0.5.'),
    (N'registries.rules.incompleteBelow', N'ru', N'Вероятно неполная, если меньше'),
    (N'registries.rules.incompleteBelow', N'kz', N'Толық емес болуы мүмкін, егер аз болса'),
    (N'registries.rules.incompleteBelowHint', N'ru', N'Сумма меньше этого числа отмечается на странице «Состав газа» как вероятно неполная; из-за этого ничего не отклоняется. Если поле пустое, берётся 90.'),
    (N'registries.rules.incompleteBelowHint', N'kz', N'Осы саннан аз қосынды «Газ құрамы» бетінде толық емес болуы мүмкін деп белгіленеді; осыған бола ештеңе қабылданбай қалмайды. Өріс бос болса, 90 алынады.'),
    (N'registries.rules.badIncompleteBelow', N'ru', N'Введите число больше 0 и меньше {target} или оставьте поле пустым.'),
    (N'registries.rules.badIncompleteBelow', N'kz', N'0-ден үлкен және {target}-ден кіші сан енгізіңіз немесе өрісті бос қалдырыңыз.'),
    (N'registries.rules.codeRequired', N'ru', N'Введите код правила.'),
    (N'registries.rules.codeRequired', N'kz', N'Ереженің кодын енгізіңіз.'),
    (N'registries.rules.message', N'ru', N'Сообщение'),
    (N'registries.rules.message', N'kz', N'Хабарлама'),
    (N'registries.rules.messageHint', N'ru', N'Этот текст видит человек, чья запись нарушает правило. Напишите, что не так и что сделать, например: «Объём отрицательный. Введите ноль или большее число.»'),
    (N'registries.rules.messageHint', N'kz', N'Бұл мәтінді жазбасы ережені бұзған адам көреді. Не дұрыс емес екенін және не істеу керегін жазыңыз, мысалы: «Көлем теріс. Нөл немесе одан үлкен сан енгізіңіз.»'),
    (N'registries.rules.messageRequired', N'ru', N'Напишите, что не так и что сделать: без сообщения человек не узнает, почему запись не подходит.'),
    (N'registries.rules.messageRequired', N'kz', N'Не дұрыс емес екенін және не істеу керегін жазыңыз: хабарламасыз адам жазбаның неге сәйкес келмейтінін білмейді.'),
    (N'registries.rules.sumOpen', N'ru', N'Сохранить нельзя, пока открыта «Сумма частей»: её значения ещё не попали в правило: {rules}. На вкладке «Правила» нажмите «Использовать эту сумму» или «Отмена».'),
    (N'registries.rules.sumOpen', N'kz', N'«Бөліктер қосындысы» ашық тұрғанда сақтау мүмкін емес: оның мәндері әлі ережеге енген жоқ: {rules}. «Ережелер» қойындысында «Осы қосындыны қолдану» немесе «Болдырмау» түймесін басыңыз.'),
    (N'registries.rules.fromParametersRead', N'ru', N'Это условие система пишет сама: сумма {field} в {child} должна быть {target} ± допустимое отклонение.'),
    (N'registries.rules.fromParametersRead', N'kz', N'Бұл шартты жүйе өзі жазады: {child} ішіндегі {field} қосындысы {target} ± рұқсат етілген ауытқу болуы керек.'),
    (N'registries.rules.lostParametersRead', N'ru', N'Это условие складывает части записи, но данные, из которых оно составлено, потеряны, и проверки, которым нужно допустимое отклонение, не видят правила. Попросите администратора справочников задать его заново.'),
    (N'registries.rules.lostParametersRead', N'kz', N'Бұл шарт жазбаның бөліктерін қосады, бірақ ол құрастырылған деректер жоғалған, сондықтан рұқсат етілген ауытқу қажет тексерулер ережені көрмейді. Анықтамалықтар әкімшісінен оны қайта орнатуды сұраңыз.'),
    (N'err.ECR-REG-0422.sumRuleParametersMissing', N'ru', N'Правило {ruleCode} не сохранено: его условие система составляет из того, что оно складывает, а условие изменено без этого. Скопируйте свой текст, загрузите страницу заново и используйте «Допустимое отклонение» или «Сумма частей». Если нужно другое условие, отключите это правило и добавьте новое.'),
    (N'err.ECR-REG-0422.sumRuleParametersMissing', N'kz', N'{ruleCode} ережесі сақталмады: оның шартын жүйе не қосылатынынан құрастырады, ал шарт онсыз өзгертілген. Мәтініңізді көшіріп алып, бетті қайта жүктеңіз де, «Рұқсат етілген ауытқу» немесе «Бөліктер қосындысы» пайдаланыңыз. Басқа шарт керек болса, бұл ережені өшіріп, жаңасын қосыңыз.'),
    (N'gasComposition.sumBadTolerance', N'ru', N'Σ не сравнивается со 100 %: допустимое отклонение в правиле {rule} справочника {registry} не является числом. Попросите администратора справочников исправить его на вкладке правил этого справочника.'),
    (N'gasComposition.sumBadTolerance', N'kz', N'Σ 100 %-бен салыстырылмайды: {registry} анықтамалығының {rule} ережесіндегі рұқсат етілген ауытқу сан емес. Анықтамалықтар әкімшісінен оны осы анықтамалықтың ережелер қойындысында түзетуді сұраңыз.'),
    (N'registries.rules.lostParameters', N'ru', N'Это условие складывает части записи, но данные, из которых оно составлено, потеряны, и проверки, которым нужно допустимое отклонение, не видят правила. Нажмите «Сумма частей» и выберите заново, что складывается.'),
    (N'registries.rules.lostParameters', N'kz', N'Бұл шарт жазбаның бөліктерін қосады, бірақ ол құрастырылған деректер жоғалған, сондықтан рұқсат етілген ауытқу қажет тексерулер ережені көрмейді. «Бөліктер қосындысы» түймесін басып, не қосылатынын қайта таңдаңыз.'),
    (N'registries.rules.chooseSum', N'ru', N'Сумма частей'),
    (N'registries.rules.chooseSum', N'kz', N'Бөліктер қосындысы'),
    (N'registries.rules.setSum', N'ru', N'Использовать эту сумму'),
    (N'registries.rules.setSum', N'kz', N'Осы қосындыны қолдану'),
    (N'registries.rules.child', N'ru', N'Справочник частей'),
    (N'registries.rules.child', N'kz', N'Бөліктер анықтамалығы'),
    (N'registries.rules.childField', N'ru', N'Складываемое поле'),
    (N'registries.rules.childField', N'kz', N'Қосылатын өріс'),
    (N'registries.rules.target', N'ru', N'Сумма должна быть'),
    (N'registries.rules.target', N'kz', N'Қосынды болуы керек'),
    (N'registries.rules.sumHint', N'ru', N'Условие система составит из этих значений при публикации справочника; оно заменит нынешнее условие правила.'),
    (N'registries.rules.sumHint', N'kz', N'Шартты жүйе анықтамалық жарияланғанда осы мәндерден құрастырады; ол ереженің қазіргі шартын ауыстырады.'),
    (N'registries.rules.noParts', N'ru', N'Складывать нечего'),
    (N'registries.rules.noParts', N'kz', N'Қосатын ештеңе жоқ'),
    (N'registries.rules.noPartsHint', N'ru', N'Ни один справочник не является частью этого. Добавьте в другой справочник поле, которое указывает сюда и отмечено как композиция.'),
    (N'registries.rules.noPartsHint', N'kz', N'Бірде-бір анықтамалық осының бөлігі емес. Басқа анықтамалыққа осыған сілтейтін және композиция деп белгіленген өріс қосыңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO

-- Changed texts: the new value is also in GAS-composition.sql
INSERT INTO #UiChanged ([Key], Lang, OldVal, NewVal)
SELECT v.[Key], v.Lang, v.OldVal, v.NewVal
  FROM (VALUES
    (N'gasComposition.statLowSum', N'en',
     N'Σ below 90 %',
     N'Σ below {limit} %'),
    (N'gasComposition.statLowSum', N'ru',
     N'Σ ниже 90 %',
     N'Σ ниже {limit} %'),
    (N'gasComposition.statLowSum', N'kz',
     N'Σ 90 %-дан төмен',
     N'Σ {limit} %-дан төмен'),
    (N'gasComposition.badgeLowSum', N'en',
     N'Σ < 90 %: {count}',
     N'Σ < {limit} %: {count}'),
    (N'gasComposition.badgeLowSum', N'ru',
     N'Σ < 90 %: {count}',
     N'Σ < {limit} %: {count}'),
    (N'gasComposition.badgeLowSum', N'kz',
     N'Σ < 90 %: {count}',
     N'Σ < {limit} %: {count}'),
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
