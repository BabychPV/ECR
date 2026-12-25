import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Values of a source that wait for an approved month, with the sheet and month to reopen. */
export type WaitingIssue = components['schemas']['WaitingIssueDto'];

/** One cell of {@link WaitingIssue}. */
export type WaitingIssueValue = components['schemas']['WaitingIssueValueDto'];

/** Some of the values of a {@link WaitingIssue}. */
export type WaitingValuesPage = components['schemas']['WaitingValuesPageDto'];

/**
 * The next hundred values of an issue, after those already on the screen; the issue itself carries only the first ones. `409`
 * `err.ECR-DOC-0409.waitingListChanged`: there is no such issue any more.
 */
export function getWaitingValues(documentId: number, periodKey: number, issue: Pick<WaitingIssue, 'stamp' | 'left'>, skip: number): Promise<WaitingValuesPage> {
  const query = new URLSearchParams({ periodKey: String(periodKey), stamp: issue.stamp, left: String(issue.left), skip: String(skip) });

  return apiFetch<WaitingValuesPage>(`/api/v1/documents/${String(documentId)}/waiting-values?${query.toString()}`);
}

/** What the server asks for: the sheet and month, the stamp of the issue the person has seen, and the decision. */
export type WaitingDecision = components['schemas']['LeaveAsApprovedRequest'];

/**
 * Leaves the approved values of a sheet and month, or takes that decision back; changes no number. The right is the one that reopening
 * the month asks for. `409` `err.ECR-DOC-0409.waiting…` says what has changed meanwhile: the source, the approval, or somebody has decided.
 */
export function decideWaitingValues(documentId: number, decision: WaitingDecision): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/waiting-values/decision`, {
    method: 'POST',
    body: JSON.stringify(decision),
  });
}
