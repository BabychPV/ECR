-- SEC:edit-assignment-issuer ── en: передача з вимкненим видавцем (✎ 17.12, access-gaps AC-19); ru/kz — порцією нижче ──
INSERT INTO #UiEn ([Key], Lang, Val, Scope)
SELECT v.[Key], v.Lang, v.Val, v.Scope
  FROM (VALUES
    (N'editAssign.issuerInactive', N'en', N'Inactive: issuer {issuer} is disabled', 1),
    (N'editAssign.issuerInactiveHint', N'en', N'The person who gave this assignment ({issuer}) is disabled, so the assignment does not work: its people cannot see or fill this part. Reassign it to keep it working.', 1),
    (N'editAssign.reassignIssuer', N'en', N'Reassign', 1),
    (N'editAssign.done.issuerReassigned', N'en', N'Assignment «{slice}» reassigned and works again', 1),
    (N'health.orphanedAssignments.title', N'en', N'Assignments of disabled users: {count}', 1),
    (N'health.orphanedAssignments.text', N'en', N'These assignments were given by people who are now disabled, so they do not work: their people cannot see or fill the data. Reassign them to the owners of the documents.', 1),
    (N'health.orphanedAssignments.reassign', N'en', N'Reassign to document owners', 1),
    (N'health.orphanedAssignments.done', N'en', N'Reassigned: {reassigned}. Skipped: {skipped} — the document owner is disabled (transfer ownership first) or the assignment changed meanwhile.', 1)
       ) AS v ([Key], Lang, Val, Scope)
OPTION (RECOMPILE);
GO
-- SEC:edit-assignment-issuer ── ru/kz ──
-- ⚠ kz — робочий переклад, на звірку термінологу.
INSERT INTO #I18N ([Key], Lang, Val)
SELECT v.[Key], v.Lang, v.Val
  FROM (VALUES
    (N'editAssign.issuerInactive', N'ru', N'Не действует: выдавший {issuer} отключён'),
    (N'editAssign.issuerInactive', N'kz', N'Әрекет етпейді: берген {issuer} өшірілген'),
    (N'editAssign.issuerInactiveHint', N'ru', N'Выдавший эту передачу ({issuer}) отключён, поэтому передача не действует: исполнители не видят и не заполняют эту часть. Переназначьте её, чтобы она снова работала.'),
    (N'editAssign.issuerInactiveHint', N'kz', N'Бұл тапсырманы берген ({issuer}) өшірілген, сондықтан тапсырма әрекет етпейді: орындаушылар бұл бөлікті көрмейді және толтырмайды. Қайта жұмыс істеуі үшін оны қайта тағайындаңыз.'),
    (N'editAssign.reassignIssuer', N'ru', N'Переназначить'),
    (N'editAssign.reassignIssuer', N'kz', N'Қайта тағайындау'),
    (N'editAssign.done.issuerReassigned', N'ru', N'Передача «{slice}» переназначена и снова действует'),
    (N'editAssign.done.issuerReassigned', N'kz', N'«{slice}» тапсырмасы қайта тағайындалды және қайта әрекет етеді'),
    (N'health.orphanedAssignments.title', N'ru', N'Передачи отключённых пользователей: {count}'),
    (N'health.orphanedAssignments.title', N'kz', N'Өшірілген пайдаланушылардың тапсырмалары: {count}'),
    (N'health.orphanedAssignments.text', N'ru', N'Эти передачи выдали люди, которые теперь отключены, поэтому они не действуют: исполнители не видят и не заполняют данные. Переназначьте их владельцам документов.'),
    (N'health.orphanedAssignments.text', N'kz', N'Бұл тапсырмаларды қазір өшірілген адамдар берген, сондықтан олар әрекет етпейді: орындаушылар деректерді көрмейді және толтырмайды. Оларды құжат иелеріне қайта тағайындаңыз.'),
    (N'health.orphanedAssignments.reassign', N'ru', N'Переназначить владельцам документов'),
    (N'health.orphanedAssignments.reassign', N'kz', N'Құжат иелеріне қайта тағайындау'),
    (N'health.orphanedAssignments.done', N'ru', N'Переназначено: {reassigned}. Пропущено: {skipped} — владелец документа отключён (сначала передайте владение) или передача тем временем изменилась.'),
    (N'health.orphanedAssignments.done', N'kz', N'Қайта тағайындалды: {reassigned}. Өткізілді: {skipped} — құжат иесі өшірілген (алдымен иелікті беріңіз) немесе тапсырма осы уақытта өзгерді.')
       ) AS v ([Key], Lang, Val)
OPTION (RECOMPILE);
GO
-- SEC:edit-assignment-issuer ── кінець секції ──
