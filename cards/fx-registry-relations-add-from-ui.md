# fx-registry-relations-add-from-ui — the Relations tab can't add a relation; only a Lookup field does it

Статус: planned
Пріоритет: P3
Після: —
Клас: M
Знайшов: людина 21.12: «додай в кінець картку по довідникам і питання як додати звязок з UI гадаю ніяк». Fact on main: the Relations tab only lists relations derived from fields and data and lets you change the target of an existing link (RegistryConstructor.tsx:309-336). The way to add one is on the Fields tab: add a field of type `Lookup` (definition.ts:20-27, RegistryFieldForm.tsx:71) with a target registry, then Save draft / Save and publish. Many-to-many links come only from data, and master-detail only from «Edit with parts». The human did not see this path; not yet checked by clicking on live.
Правило: for any registry, a user with the right can add, retarget and remove a relation from the Relations tab itself (it creates or edits the Lookup field under the hood, through the same draft → publish with Reason), and the tab says where each relation comes from.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-0 | human's case: in a registry with several relations, add a relation to another registry from the Relations tab, publish, and see it in the list and in Where used | e2e + live pass | |
| AC-1 | «Add relation» on the Relations tab: pick a field name and target registry → a Lookup field in the draft; disabled without the right; UI texts en/ru/kz | test + screenshot 1366/1600 | |
| AC-2 | remove/retarget follows the existing server rule (refused while records hold values) with a clear message | test | |
| AC-3 | each row says its origin (field / data many-to-many / master-detail) and links to the field | screenshot | |
| AC-U | same on another registry, hierarchical and flat, created in the test | test | |
| AC-P | не застосовно: designer UI over the existing draft API (no new queries per row) | — | |
