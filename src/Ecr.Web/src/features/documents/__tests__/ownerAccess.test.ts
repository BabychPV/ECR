import { afterEach, describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import { deleteDocument } from '@/features/documents/documentActionsApi';
import type { MeDto } from '@/shared/session/useSession';
import { limitRefusalDocuments } from '@/features/documents/CreateDocumentModal';
import { lostDataHidden, lostDataLines } from '@/features/documents/lostData';
import { hasDocumentGrant, roleGrantsApply } from '@/features/documents/projectGrant';
import { accessModeBusyItems } from '@/features/projects/documentAccessMode';

/**
 * P-1129-ACCESS (порція 5): клієнт лише показує рішення сервера.
 * ⛔ Мутації: `roleGrantsApply` завжди true — червоніє «виконавець»; `limitRefusalDocuments` без перевірки коду — червоніє
 * «інша відмова»; `lostDataLines` без ключа — червоніє «інша відмова».
 */
function refusal(errorCode: string, extensions2: Record<string, unknown>): EcrApiError {
  return new EcrApiError({ title: 'x', status: 409, errorCode, correlationId: 'c', extensions2 });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const me = { grants: { 'Project:7': 'Manage' }, denies: [] } as unknown as MeDto;

describe('режим власника на клієнті', () => {
  it('роль на проєкт діє у Legacy, у власному документі й з ViewAll, але не у виконавця', () => {
    expect(roleGrantsApply({ documentAccessMode: 'Legacy', myAccess: 'Role' })).toBe(true);
    expect(roleGrantsApply({})).toBe(true);
    expect(roleGrantsApply({ documentAccessMode: 'OwnerScoped', myAccess: 'Owner' })).toBe(true);
    expect(roleGrantsApply({ documentAccessMode: 'OwnerScoped', myAccess: 'ViewAll' })).toBe(true);
    expect(roleGrantsApply({ documentAccessMode: 'OwnerScoped', myAccess: 'Participant' })).toBe(false);
    expect(roleGrantsApply({ documentAccessMode: 'OwnerScoped', myAccess: null })).toBe(false);

    expect(hasDocumentGrant(me, { projectId: 7, documentAccessMode: 'OwnerScoped', myAccess: 'Owner' }, 'Write')).toBe(true);
    expect(hasDocumentGrant(me, { projectId: 7, documentAccessMode: 'OwnerScoped', myAccess: 'Participant' }, 'Write')).toBe(false);
    expect(hasDocumentGrant(me, { projectId: 8, documentAccessMode: 'Legacy', myAccess: 'Role' }, 'Write')).toBe(false);
  });

  it('ліміт шаблону: номери видимих документів; інша відмова — null', () => {
    expect(limitRefusalDocuments(refusal('ECR-DOC-4092', { existingDocumentIds: ['5', '9', 'x'] }))).toEqual([5, 9]);
    expect(limitRefusalDocuments(refusal('ECR-DOC-4092', { existingDocumentId: '5' }))).toEqual([5]);
    expect(limitRefusalDocuments(refusal('ECR-DOC-4092', {}))).toEqual([]);
    expect(limitRefusalDocuments(refusal('ECR-DOC-0409', { existingDocumentIds: ['5'] }))).toBeNull();
    expect(limitRefusalDocuments(null)).toBeNull();
  });

  it('R1: чиї дані зникнуть; схований аркуш не називається; інша відмова — null', () => {
    const rows = lostDataLines(
      refusal('ECR-DOC-0409', {
        messageKey: 'err.ECR-DOC-0409.deleteHasAssigneeData',
        lostData: [
          { displayName: 'Ann', sheetCode: 'S1', tableCode: 'T1', periodKey: 202601, edits: 3 },
          { displayName: 'Bob', sheetCode: null, tableCode: null, periodKey: 202602, edits: 1 },
        ],
      }),
    );
    expect(rows).toHaveLength(2);
    expect(rows?.[0]).toMatchObject({ name: 'Ann', edits: 3 });
    expect(rows?.[0]?.place.startsWith('S1 · T1 · ')).toBe(true);
    expect(rows?.[1]?.place).not.toContain('·');
    expect(lostDataLines(refusal('ECR-DOC-0409', { messageKey: 'err.ECR-DOC-0409.deleteClosedPeriod' }))).toBeNull();
    expect(lostDataLines(new Error('x'))).toBeNull();
  });

  it('the edits the list does not show are counted; another refusal has none', () => {
    const key = 'err.ECR-DOC-0409.deleteHasAssigneeData';
    expect(lostDataHidden(refusal('ECR-DOC-0409', { messageKey: key, lostData: [], hiddenEdits: 7 }))).toBe(7);
    expect(lostDataHidden(refusal('ECR-DOC-0409', { messageKey: key, lostData: [] }))).toBe(0);
    expect(lostDataHidden(refusal('ECR-DOC-0409', { messageKey: 'other', hiddenEdits: 7 }))).toBe(0);
  });

  it('R1: підтвердження втрати даних іде в запиті лише коли людина його дала', async () => {
    const urls: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        urls.push(`${(init?.method ?? 'GET').toUpperCase()} ${String(input)}`);

        return Promise.resolve(new Response(null, { status: 204 }));
      }),
    );

    await deleteDocument(5);
    await deleteDocument(5, true);

    expect(urls).toEqual(['DELETE /api/v1/documents/5', 'DELETE /api/v1/documents/5?confirmLostData=true']);
  });
  it('accessModeBusy: перелік причин лише зі свого коду', () => {
    expect(accessModeBusyItems(refusal('ECR-PRJ-4091', { items: [{ kind: 'SubmittedSheet' }] }))).toHaveLength(1);
    expect(accessModeBusyItems(refusal('ECR-PRJ-4091', {}))).toEqual([]);
    expect(accessModeBusyItems(refusal('ECR-PRD-0409', { items: [1] }))).toBeNull();
  });
});
