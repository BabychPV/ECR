-- COLL:defer-cap ── ru/kz стелі відкладень задачі (борг O1); власна порція ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'jobs.deferralExhausted', N'ru', N'Остановлено: задача ждала освобождения ресурса {resource} {waited} — дольше предела откладывания. Проверьте, что удерживает ресурс, и перезапустите задачу.'),
    (N'jobs.deferralExhausted', N'kz', N'Тоқтатылды: тапсырма {resource} ресурсының босауын {waited} күтті — кейінге қалдыру шегінен ұзақ. Ресурсты не ұстап тұрғанын тексеріп, тапсырманы қайта іске қосыңыз.'),
    (N'jobs.saveStillOpen', N'ru', N'Остановлено: пересчёт ждал {waited}, потому что сохранение этого документа ещё не закончилось (импорт, обновление из источника или большая правка), а без него числа были бы неполными. Ничего не записано, прежние результаты остаются. Когда сохранение закончится, пересчитайте документ снова; если его нет среди задач, сообщите администратору.'),
    (N'jobs.saveStillOpen', N'kz', N'Тоқтатылды: қайта есептеу {waited} күтті, себебі осы құжатты сақтау әлі аяқталмаған (импорт, дереккөзден жаңарту немесе үлкен өзгеріс), онсыз сандар толық болмас еді. Ештеңе жазылған жоқ, бұрынғы нәтижелер қалады. Сақтау аяқталған соң, құжатты қайта есептеңіз; ол тапсырмалар арасында болмаса, әкімшіге хабарлаңыз.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- COLL:defer-cap ── кінець секції ──

-- COLL:defer-cap ── Стеля відкладень задачі, що чекає зайнятий ресурс (борг O1, `JobDeferral`, `JobWorker`, `QuartzJobAdapter`) ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    -- `{resource}` — ім'я лока (`ecr:recalc:doc:{id}`), `{waited}` — hh:mm:ss від першого відкладення. Failed без ретраю.
    (N'jobs.deferralExhausted',                 N'en', N'Stopped: the job waited {waited} for resource {resource} to be released, longer than the deferral limit. Check what holds the resource, then restart the job.', 1),
    -- A save of the document stayed open for the whole limit (JournalOrder): no lock name, a person cannot do anything with it.
    (N'jobs.saveStillOpen',                     N'en', N'Stopped: the recalculation waited {waited} because a save of this document has not ended yet (an import, a refresh from a source or a large edit), and without it the numbers would be incomplete. Nothing was written, the previous results stay. When the save has ended, recalculate the document again; if it is not among the jobs, tell the administrator.', 1)
    -- ru/kz — окремою порцією `COLL:defer-cap` у блоці I18N нижче.
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- COLL:defer-cap ── кінець секції ──
