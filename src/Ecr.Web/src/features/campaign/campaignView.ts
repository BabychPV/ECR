import type {
  CampaignActor,
  CampaignAttention,
  CampaignDocumentFilter,
  CampaignDocumentRow,
  CampaignDocuments,
  CampaignProjectRow,
} from '@/features/campaign/api';
import type { components } from '@/api/schema';
import type { StatusTone } from '@/shared/ui/StatusBadge';

/**
 * Presentation of the by-document campaign on screen (mockup ★).
 *
 * ⛔ There is NO rule here for "who delays", "how many of what" or order: the class (`attention`), deadlines, totals and the
 * "worst first" order are computed by the SERVER (`GetCampaignDocumentsHandler`). A client copy of the rule already existed
 * (`isLagging`, `campaignTotals`) and diverged from the server twice. Here — only the layout of already ordered rows into
 * sections and tones.
 */

/**
 * ✎ F-6: documents in the period IN GENERAL — the sum over projects (the server returns the list in full), not `totals.documents`: those
 * describe the scope (project ∩ search), and a search with no matches would otherwise pass itself off as "no documents in the period".
 */
export function periodDocuments(page: Pick<CampaignDocuments, 'projects'>): number {
  return page.projects.reduce((sum, project) => sum + project.documents, 0);
}

/** How to group rows. The mockup's "Site" does not exist in ECR (there is no site entity) — the report type (template) is used instead. */
export type CampaignGrouping = 'project' | 'template' | 'actor';

/** A flow band stage — the sheet state. */
export type SheetStage = 'Rejected' | 'Draft' | 'Submitted' | 'Approved';

type LocalizedText = components['schemas']['LocalizedText'];

/** A list section. */
export interface CampaignGroup {
  readonly key: string;
  readonly kind: CampaignGrouping;
  readonly project: CampaignProjectRow | null;
  readonly templateName: LocalizedText | null;
  readonly actor: CampaignActor | null;
  /** Names of those who must act, over all rows of the section (B2), without repeats. */
  readonly names: readonly string[];
  readonly rows: readonly CampaignDocumentRow[];
  readonly overdue: number;
  readonly atRisk: number;
}

/**
 * Tone of the attention class: overdue and "rejected/returned" — `danger`, at risk — `warning`, the rest are neutral
 * (`L3`: color only for a problem).
 */
export function attentionTone(attention: CampaignAttention): StatusTone {
  switch (attention) {
    case 'Overdue':
    case 'Rework':
      return 'danger';
    case 'AtRisk':
      return 'warning';
    case 'OnTrack':
    case 'Done':
      return 'neutral';
  }
}

/** Server filter of a flow band stage; `null` — the stage does not filter (approved is the "Approved" chip). */
export function stageFilter(stage: SheetStage): CampaignDocumentFilter | null {
  switch (stage) {
    case 'Rejected':
      return 'HasRejected';
    case 'Draft':
      return 'HasDraft';
    case 'Submitted':
      return 'HasSubmitted';
    case 'Approved':
      return null;
  }
}

/** Row section key. */
function keyOf(row: CampaignDocumentRow, grouping: CampaignGrouping): string {
  switch (grouping) {
    case 'project':
      return `p:${String(row.projectId)}`;
    case 'template':
      return `t:${row.templateId === null ? '-' : String(row.templateId)}`;
    case 'actor':
      // Role and the same people — one section: "whom to nudge" (B2).
      return `a:${row.nextStep?.actor ?? '-'}|${(row.nextStep?.names ?? []).join(', ')}`;
  }
}

/**
 * Page rows → sections.
 *
 * ⚠ Section order — by first appearance in the server order (the worst document of the first section is the worst on the
 * page); the row order within is the server's, without re-sorting.
 */
export function groupRows(page: CampaignDocuments, grouping: CampaignGrouping): CampaignGroup[] {
  const projects = new Map(page.projects.map((project) => [project.projectId, project]));
  const order: string[] = [];
  const rowsOf = new Map<string, CampaignDocumentRow[]>();

  for (const row of page.items) {
    const key = keyOf(row, grouping);
    let bucket = rowsOf.get(key);
    if (bucket === undefined) {
      bucket = [];
      rowsOf.set(key, bucket);
      order.push(key);
    }
    bucket.push(row);
  }

  return order.map((key) => {
    const rows = rowsOf.get(key) ?? [];
    const first = rows[0];
    const names = [...new Set(rows.flatMap((row) => row.nextStep?.names ?? []))];

    return {
      key,
      kind: grouping,
      project: grouping === 'project' && first !== undefined ? (projects.get(first.projectId) ?? null) : null,
      templateName: grouping === 'template' ? (first?.templateNameL10n ?? null) : null,
      actor: grouping === 'actor' ? (first?.nextStep?.actor ?? null) : null,
      names: grouping === 'actor' ? names : [],
      rows,
      overdue: rows.filter((row) => row.attention === 'Overdue').length,
      atRisk: rows.filter((row) => row.attention === 'AtRisk').length,
    };
  });
}
