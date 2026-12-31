-- OWNER:stand-in ── a person who works in the documents of an owner in their place; en ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'deny.StandInMayNotReopenApproved', N'en', N'This sheet is approved. You stand in for the owner without the right to approve, so you cannot return it for editing. The owner can do it, or a stand-in who may also approve.', 1),
    (N'err.ECR-DOC-0422.standInIsOwner', N'en', N'The owner and the stand-in are the same person. Choose another person.', 1),
    (N'err.ECR-DOC-0422.standInNamesSelf', N'en', N'You cannot name yourself as a stand-in or change an entry about yourself. Ask the owner or an administrator.', 1),
    (N'err.ECR-DOC-0422.standInDays', N'en', N'The last day is before the first day.', 1),
    (N'err.ECR-DOC-0422.standInPast', N'en', N'The last day has already passed. Choose today or a later day.', 1),
    (N'err.ECR-DOC-0422.standInTooLong', N'en', N'A stand-in can be set for at most {max} days.', 1),
    (N'err.ECR-DOC-0422.standInNoDocuments', N'en', N'No documents are chosen. Choose at least one, or all documents.', 1),
    (N'err.ECR-DOC-0422.standInTooManyDocuments', N'en', N'At most {max} documents can be chosen. For more, choose all documents.', 1),
    (N'err.ECR-DOC-0409.standInOver', N'en', N'This entry is over and cannot be changed. Make a new one.', 1),
    (N'err.ECR-DOC-0409.standInEnded', N'en', N'You no longer work in this document in place of its owner, so nothing was saved. Reload the page.', 1),
    (N'err.ECR-DOC-0409.standInEnded.title', N'en', N'Not saved', 1),
    (N'err.ECR-DOC-0422.standInIsOwner.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0422.standInNamesSelf.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0422.standInDays.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0422.standInPast.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0422.standInTooLong.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0422.standInNoDocuments.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0422.standInTooManyDocuments.title', N'en', N'The stand-in is not saved', 1),
    (N'err.ECR-DOC-0409.standInOver.title', N'en', N'The stand-in is not saved', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- OWNER:stand-in ── ru/kz; ⚠ kz is a working translation, to be checked by a terminologist ──
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'deny.StandInMayNotReopenApproved', N'ru', N'Лист утверждён. Вы замещаете владельца без права утверждать, поэтому вернуть его на редактирование не можете. Это может сделать владелец или заместитель, которому разрешено утверждать.'),
    (N'deny.StandInMayNotReopenApproved', N'kz', N'Парақ бекітілген. Сіз иесін бекіту құқығынсыз алмастырып отырсыз, сондықтан оны өңдеуге қайтара алмайсыз. Мұны иесі немесе бекітуге рұқсаты бар алмастырушы жасай алады.'),
    (N'err.ECR-DOC-0422.standInIsOwner', N'ru', N'Владелец и заместитель — один и тот же человек. Выберите другого человека.'),
    (N'err.ECR-DOC-0422.standInIsOwner', N'kz', N'Иесі мен алмастырушы — бір адам. Басқа адамды таңдаңыз.'),
    (N'err.ECR-DOC-0422.standInNamesSelf', N'ru', N'Нельзя назначить заместителем себя или изменить запись о себе. Обратитесь к владельцу или администратору.'),
    (N'err.ECR-DOC-0422.standInNamesSelf', N'kz', N'Өзіңізді алмастырушы етіп тағайындауға немесе өзіңіз туралы жазбаны өзгертуге болмайды. Иесіне немесе әкімшіге хабарласыңыз.'),
    (N'err.ECR-DOC-0422.standInDays', N'ru', N'Последний день раньше первого.'),
    (N'err.ECR-DOC-0422.standInDays', N'kz', N'Соңғы күн бірінші күннен бұрын.'),
    (N'err.ECR-DOC-0422.standInPast', N'ru', N'Последний день уже прошёл. Выберите сегодняшний или более поздний день.'),
    (N'err.ECR-DOC-0422.standInPast', N'kz', N'Соңғы күн өтіп кетті. Бүгінгі немесе одан кейінгі күнді таңдаңыз.'),
    (N'err.ECR-DOC-0422.standInTooLong', N'ru', N'Заместителя можно назначить не более чем на {max} дней.'),
    (N'err.ECR-DOC-0422.standInTooLong', N'kz', N'Алмастырушыны ең көбі {max} күнге тағайындауға болады.'),
    (N'err.ECR-DOC-0422.standInNoDocuments', N'ru', N'Документы не выбраны. Выберите хотя бы один или все документы.'),
    (N'err.ECR-DOC-0422.standInNoDocuments', N'kz', N'Құжаттар таңдалмаған. Кемінде біреуін немесе барлық құжатты таңдаңыз.'),
    (N'err.ECR-DOC-0422.standInTooManyDocuments', N'ru', N'Можно выбрать не более {max} документов. Если нужно больше, выберите все документы.'),
    (N'err.ECR-DOC-0422.standInTooManyDocuments', N'kz', N'Ең көбі {max} құжат таңдауға болады. Көбірек керек болса, барлық құжатты таңдаңыз.'),
    (N'err.ECR-DOC-0409.standInOver', N'ru', N'Это замещение закончилось, изменить его нельзя. Создайте новое.'),
    (N'err.ECR-DOC-0409.standInOver', N'kz', N'Бұл алмастыру аяқталды, оны өзгертуге болмайды. Жаңасын жасаңыз.'),
    (N'err.ECR-DOC-0409.standInEnded', N'ru', N'Вы больше не работаете в этом документе вместо владельца, поэтому ничего не сохранено. Обновите страницу.'),
    (N'err.ECR-DOC-0409.standInEnded', N'kz', N'Сіз бұл құжатта иесінің орнына енді жұмыс істемейсіз, сондықтан ештеңе сақталмады. Бетті жаңартыңыз.'),
    (N'err.ECR-DOC-0409.standInEnded.title', N'ru', N'Не сохранено'),
    (N'err.ECR-DOC-0409.standInEnded.title', N'kz', N'Сақталмады'),
    (N'err.ECR-DOC-0422.standInIsOwner.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInIsOwner.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0422.standInNamesSelf.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInNamesSelf.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0422.standInDays.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInDays.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0422.standInPast.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInPast.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0422.standInTooLong.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInTooLong.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0422.standInNoDocuments.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInNoDocuments.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0422.standInTooManyDocuments.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0422.standInTooManyDocuments.title', N'kz', N'Алмастыру сақталмады'),
    (N'err.ECR-DOC-0409.standInOver.title', N'ru', N'Замещение не сохранено'),
    (N'err.ECR-DOC-0409.standInOver.title', N'kz', N'Алмастыру сақталмады')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- OWNER:stand-in ── end of the section ──
