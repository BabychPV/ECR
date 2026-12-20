import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

export type AfImportRequest = components['schemas']['ImportNaeFromAfRequest'];
export type AfImportReport = components['schemas']['NaeAfImportReport'];
export type AfImportIssue = components['schemas']['NaeAfIssueDto'];

/**
 * One-time loading of the NAE structure from the PI AF tree (NAE plan N2). `dryRun` - only a report, nothing is written
 * (not even the registry); applying creates the `NAE_TREE` registry and missing nodes, existing ones are not changed.
 *
 * ⚠ The address is written in full: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal together with the method.
 */
export function importNaeFromAf(body: AfImportRequest): Promise<AfImportReport> {
  return apiFetch<AfImportReport>('/api/v1/nae-tree/af-import', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}
