/**
 * Under the prefix of the document × period: a change of the approval state and of the data re-reads it with the rest.
 * Apart from `SinceSubmission`: the live refresh asks for the marks again without loading that lazy module.
 */
export function sinceSubmissionKey(documentId: number, periodKey: number, sheetDefId: number, sheetCopyId: number | null) {
  return ['document', documentId, periodKey, 'cells-changed-since-submission', sheetDefId, sheetCopyId] as const;
}
