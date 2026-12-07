/**
 * ✎ integ-fx-grid-freshness AC-2 (тестер A-02: червона «!» у шапці після вставки 3×3, а інспектор «No issues»): помилки
 * документа з МОДЕЛІ Issues (`useDocumentIssues` → `issueTotals().documentErrors`), яку інспектор кладе в кеш запитів. Шапка
 * (`SheetFillSummary`) читає те саме число, а не сирий `errorCount` з `tables/status` (той рахує й «ще перераховується»,
 * «результати застаріли» та знахідки щойно виправлених комірок, які Issues не показує). `null` — перевірки моделі ще немає. Запиту за цим ключем немає.
 */
export const issueErrorsKey = (documentId: number, periodKey: number) => ['document', documentId, periodKey, 'issue-errors'] as const;
