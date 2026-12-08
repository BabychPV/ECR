import type { components } from '@/api/schema';

/** Ціль подання аркуша за період (`GET …/submission-target`). */
export type SubmissionTarget = components['schemas']['SubmissionTargetDto'];

/**
 * Ключ відповіді `GET …/submission-target` для аркуша й відкритого на екрані періоду.
 *
 * ⚠ Окремий префікс, а не `['document', id, period]`: подання іде в ІНШИЙ період, ніж відкритий (D-441),
 * і скидання ключа відкритого періоду цю відповідь не оновило б. `SheetActions` скидає
 * `['submission-target', id]` після кожної дії робочого процесу.
 *
 * ✎ perf-live-doc96 (бюджет D-132): окремий модуль без запитів — сторінка документа бере ключ статично, а сам запит
 * (`fetchSubmissionTarget` з пакетуванням, `./api`) — лінивим імпортом, поза вагою маршруту.
 */
export function submissionTargetKey(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
): readonly unknown[] {
  return sheetCopyId === null
    ? ['submission-target', documentId, sheetDefId, periodKey]
    : ['submission-target', documentId, sheetDefId, periodKey, sheetCopyId];
}
