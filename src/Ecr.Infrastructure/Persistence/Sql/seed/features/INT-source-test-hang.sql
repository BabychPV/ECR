-- INT:source-test-hang ── ru/kz: перевірка з'єднання без вікна «Причина», статус у сповіщеннях, дедлайн перевірки (дефект 2026-12-09); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'integration.test.timeout', N'ru', N'Источник не ответил за {seconds} с. Проверьте сеть и повторите.'),
    (N'integration.test.timeout', N'kz', N'Көз {seconds} с ішінде жауап бермеді. Желіні тексеріп, қайталаңыз.'),
    (N'sources.testWaiting', N'ru', N'Ждём ответа источника…'),
    (N'sources.testWaiting', N'kz', N'Көздің жауабын күтудеміз…'),
    (N'sources.testStop', N'ru', N'Отменить'),
    (N'sources.testStop', N'kz', N'Болдырмау'),
    (N'sources.testAborted', N'ru', N'Проверка прервана'),
    (N'sources.testAborted', N'kz', N'Тексеру тоқтатылды')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- INT:source-test-hang ── кінець секції ──

-- INT:source-test-hang ── en: ті самі ключі; ru/kz — порцією INT:source-test-hang вище ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'integration.test.timeout', N'en', N'The source did not answer within {seconds} s. Check the network and try again.', 1),
    (N'sources.testWaiting', N'en', N'Waiting for the source to answer…', 1),
    (N'sources.testStop', N'en', N'Cancel', 1),
    (N'sources.testAborted', N'en', N'The test was stopped', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- INT:source-test-hang ── кінець секції ──

-- INT:source-test-hang ── прибрані ключі: поля «Причина» в перевірці з'єднання більше немає (рішення замовника 09.12) ──
INSERT INTO #UiRemoved ([Key], Lang, OldVal)
SELECT v.[Key], v.Lang, v.OldVal
  FROM (VALUES
    (N'sources.testReason', N'en', N'Reason'),
    (N'sources.testReason', N'ru', N'Причина'),
    (N'sources.testReason', N'kz', N'Себебі'),
    (N'sources.testReasonHint', N'en', N'Required: the test is written to the security log.'),
    (N'sources.testReasonHint', N'ru', N'Обязательно: проверка записывается в журнал безопасности.'),
    (N'sources.testReasonHint', N'kz', N'Міндетті: тексеру қауіпсіздік журналына жазылады.'),
    (N'err.ECR-REQ-0422.dataSourceTestReason', N'en', N'A reason of up to 400 characters is required to test the connection: the attempt is recorded in the security journal.'),
    (N'err.ECR-REQ-0422.dataSourceTestReason', N'ru', N'Для проверки подключения нужна причина длиной до 400 символов: попытка записывается в журнал безопасности.'),
    (N'err.ECR-REQ-0422.dataSourceTestReason', N'kz', N'Қосылымды тексеру үшін 400 таңбаға дейінгі себеп қажет: әрекет қауіпсіздік журналына жазылады.')
       ) AS v ([Key], Lang, OldVal)
OPTION (RECOMPILE);
GO
-- INT:source-test-hang ── кінець секції ──
