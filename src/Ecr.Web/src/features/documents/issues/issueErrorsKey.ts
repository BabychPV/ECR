/**
 * ✎ integ-fx-grid-freshness AC-2 (тестер A-02: червона «!» у шапці після вставки 3×3, а інспектор «No issues»): помилки
 * документа з МОДЕЛІ Issues, яку інспектор кладе в кеш запитів. Шапка (`SheetFillSummary`) читає те саме, а не сирий
 * `errorCount` з `tables/status` (той рахує й «ще перераховується», «результати застаріли» та знахідки щойно виправлених
 * комірок, які Issues не показує). Запиту за цим ключем немає.
 *
 * ✎ fx-issues-counters-1215: значення — `IssueSummary` (`issueSummary`: документ і активний аркуш, помилки й попередження),
 * той самий підсумок, що в кнопки Issues і тосту; `null` — перевірки моделі ще немає.
 */
export const issueErrorsKey = (documentId: number, periodKey: number) => ['document', documentId, periodKey, 'issue-errors'] as const;
