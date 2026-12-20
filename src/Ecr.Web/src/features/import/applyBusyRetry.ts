import { EcrApiError, SheetBeingSubmittedMessageKey } from '@/api/client';

/**
 * Back-off delays of the automatic retry of synchronous import apply, ms (Z1-02).
 *
 * ⚠ An object, not a bare array, only so that a test can shorten the wait; it does not change in the product.
 */
export const importBusyRetry: { delaysMs: number[] } = { delaysMs: [2_000, 4_000, 8_000] };

/**
 * Performs the import apply and repeats it if the server refused with `409 sheetBeingSubmitted`.
 *
 * ⛔ Z1-02: the server takes the workbook's sheet locks in one transaction; the first sheet waits up to 30 s, the rest —
 * without a queue (`EnterEditNoWaitAsync`, R7-Y2-02) and when busy refuse with `409 ECR-DOC-4091
 * sheetBeingSubmitted`. This is a transient refusal: the transaction was rolled back, nothing was written, the review token
 * stayed valid (`ExcelImporter` removes it only after commit) — a retry with the same request is safe, while
 * «try again in a moment» without a retry made the person repeat by hand what the client will do itself. The limit is
 * `importBusyRetry.delaysMs.length` retries, then the person is shown the same refusal.
 *
 * ⚠ Only `sheetBeingSubmitted`: other 409s (`sheetBeingEdited`, version conflict) are not cured by retrying.
 */
export async function withSheetBusyRetry<T>(run: () => Promise<T>): Promise<T> {
  for (let attempt = 0; ; attempt += 1) {
    try {
      return await run();
    } catch (error) {
      const delay = importBusyRetry.delaysMs[attempt];
      if (delay === undefined || !isSheetBeingSubmitted(error)) throw error;

      const floor = (error.problem.retryAfterSeconds ?? 0) * 1000;
      await new Promise<void>((resolve) => setTimeout(resolve, Math.max(delay, floor)));
    }
  }
}

function isSheetBeingSubmitted(error: unknown): error is EcrApiError {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === 'ECR-DOC-4091' &&
    error.problem.extensions2?.['messageKey'] === SheetBeingSubmittedMessageKey
  );
}
