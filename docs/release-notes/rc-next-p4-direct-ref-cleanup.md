# Реліз-нотатки: P4 «прямі посилання» — прибрано довідник складу HSE400, зв'язку джерела й шар підміни

Склад газу HSE400 → Land читається прямим посиланням `DOCVALUE` (P1–P3). P4 прибирає те, що лишилося від старого шляху.

**Обсяг.** Міграція EF `P4DropDocumentSourceBinding` (знімає `cfg.DocumentSourceBinding`, переносить стан-ворота, політику й перемикач перерахунку в `cfg.Template`; відмовляє з переліком, якщо лишилися живі посилання на довідник складу). Контракт API змінено (`openapi.snapshot.json`, `schema.d.ts`). Сід — файл `HSE400-direct-ref-cleanup.sql` (нові, змінені й прибрані ключі). GRANT-ів нових немає (`cfg.DocumentSourceBinding` застосунок більше не читає; нових об'єктів БД немає).

## Для адміністратора

- `/api/v1/document-source-bindings` **прибрано**. Натомість `GET /api/v1/document-sources` і `PUT /api/v1/document-sources/{templateId}/source-state` та `/flags` (те саме право `Calculation.ManageSourceBinding`). Екран «Граф залежностей»: перемикачі «Любые данные / Только утверждённые» і «Пересчитывать зависимые» тепер на картці шаблону-джерела; перемикача «Читати склад з документа» немає (читання з документа — єдиний шлях).
- Сторінка «Здоров'я системи»: рядок «Land: склад газу з документа HSE400» і банер «Land читає склад з довідника» **прибрано**; блок `calculations` у `GET /api/v1/health/facts` більше не віддає `hse400Composition*`.
- Довідник `LAND_HSE400_COMPOSITION` знімається штатною функцією видалення довідників; посилання з неактуальних версій показуються в діалозі остаточного видалення (рядок «Не блокируют») і видаляються разом із довідником.
- Журнал безпеки: подія `DocumentSourceChanged` замість `DocumentSourceBindingChanged`; рядки зв'язок збережено одним записом `DocumentSourceBindingRetired`.
- Відкат після P4 — лише RESTORE із бекапу (за словом людини).

## Для тестувальника

- Т-26/Т-27/Т-29 у `TESTER-GUIDE.md` оновлено під `document-sources` і `cfg.Template.SourcePolicy`.
- e2e: `sourceImpactWorld.ts` будує споживача формулою `DOCVALUE`; політику джерела ставить `tools/e2e/source-impact-settings.sql` (замість `source-impact-binding.sql`).