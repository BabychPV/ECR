import { describe, expect, it } from 'vitest';
import type { CampaignDocumentRow, CampaignDocuments } from '@/features/campaign/api';
import { attentionTone, groupRows, periodDocuments, stageFilter } from '@/features/campaign/campaignView';

/**
 * Campaign layout by sections (mockup ★).
 *
 * ⛔ The client does NOT re-sort: the order of rows within a section and the order of sections — from the server order
 * (first appearance). A re-sorted page would pass itself off as the whole list.
 */

function row(id: number, projectId: number, extra: Partial<CampaignDocumentRow> = {}): CampaignDocumentRow {
  return {
    documentId: id,
    documentCode: `D${String(id)}`,
    nameL10n: null,
    templateId: null,
    templateNameL10n: null,
    projectId,
    projectCode: `P${String(projectId)}`,
    state: 'Draft',
    draft: 1,
    submitted: 0,
    rejected: 0,
    approved: 0,
    waived: 0,
    returned: 0,
    progress: 'InProgress',
    attention: 'OnTrack',
    lastDay: null,
    daysLeft: null,
    ownLastDay: false,
    waitingSince: null,
    waitingDays: null,
    nextStep: null,
    canOpen: true,
    ...extra,
  };
}

function page(items: CampaignDocumentRow[]): CampaignDocuments {
  return {
    periodKey: 202601,
    atRiskDays: 3,
    totals: {
      projects: 2,
      documents: items.length,
      draft: 0,
      submitted: 0,
      rejected: 0,
      approved: 0,
      sheetsTotal: 0,
      sheetsDraft: 0,
      sheetsSubmitted: 0,
      sheetsRejected: 0,
      sheetsApproved: 0,
      sheetsWaived: 0,
      overdue: 0,
      atRisk: 0,
      inProgress: 0,
      done: 0,
      attention: 0,
      rework: 0,
      onTrack: 0,
    },
    nextDeadline: null,
    projects: [],
    items,
    matching: items.length,
    nextCursor: null,
    filterApplied: true,
  };
}

describe('campaignView: секції', () => {
  it('за проєктом — у порядку першої появи, рядки в серверному порядку, лічильники позаду', () => {
    const groups = groupRows(
      page([
        row(1, 20, { attention: 'Overdue' }),
        row(2, 10, { attention: 'AtRisk' }),
        row(3, 20, { attention: 'AtRisk' }),
        row(4, 10),
      ]),
      'project',
    );

    expect(groups.map((g) => g.key)).toEqual(['p:20', 'p:10']);
    expect(groups[0]?.rows.map((r) => r.documentId)).toEqual([1, 3]);
    expect(groups[0]?.overdue).toBe(1);
    expect(groups[0]?.atRisk).toBe(1);
    expect(groups[1]?.rows.map((r) => r.documentId)).toEqual([2, 4]);
  });

  it('за тим, хто діє, — роль і ті самі люди; імена секції без повторів', () => {
    const alice = { actor: 'DataEntry' as const, names: ['Alice'], namesTruncated: false };
    const groups = groupRows(
      page([
        row(1, 10, { nextStep: alice }),
        row(2, 10, { nextStep: { actor: 'Approver', names: ['Bob'], namesTruncated: false } }),
        row(3, 11, { nextStep: alice }),
        row(4, 11, { nextStep: null }),
      ]),
      'actor',
    );

    expect(groups.map((g) => g.key)).toEqual(['a:DataEntry|Alice', 'a:Approver|Bob', 'a:-|']);
    expect(groups[0]?.rows.map((r) => r.documentId)).toEqual([1, 3]);
    expect(groups[0]?.names).toEqual(['Alice']);
    expect(groups[2]?.actor).toBeNull();
  });

  it('за типом звіту — документ без шаблону окремою секцією', () => {
    const groups = groupRows(page([row(1, 10, { templateId: 5 }), row(2, 10), row(3, 11, { templateId: 5 })]), 'template');

    expect(groups.map((g) => g.key)).toEqual(['t:5', 't:-']);
    expect(groups[0]?.rows.map((r) => r.documentId)).toEqual([1, 3]);
  });
});

describe('campaignView: тони й етапи', () => {
  it('L3: колір лише в проблеми', () => {
    expect(attentionTone('Overdue')).toBe('danger');
    expect(attentionTone('Rework')).toBe('danger');
    expect(attentionTone('AtRisk')).toBe('warning');
    expect(attentionTone('OnTrack')).toBe('neutral');
    expect(attentionTone('Done')).toBe('neutral');
  });

  it('етапи смуги — серверні фільтри; затверджені не фільтрують', () => {
    expect(stageFilter('Rejected')).toBe('HasRejected');
    expect(stageFilter('Draft')).toBe('HasDraft');
    expect(stageFilter('Submitted')).toBe('HasSubmitted');
    expect(stageFilter('Approved')).toBeNull();
  });
});

describe('документи періоду (F-6)', () => {
  it('сума по повному переліку проєктів, а не підсумки обсягу', () => {
    const projects = [{ documents: 3 }, { documents: 0 }, { documents: 4 }] as CampaignDocuments['projects'];

    expect(periodDocuments({ projects })).toBe(7);
    expect(periodDocuments({ projects: [] })).toBe(0);
  });
});
