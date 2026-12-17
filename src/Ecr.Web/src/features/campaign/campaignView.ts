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
 * Подання кампанії по документах на екрані (макет ★).
 *
 * ⛔ Тут НЕМАЄ жодного правила «хто затримує», «скільки чого» чи порядку: клас (`attention`), строки, підсумки й
 * порядок «спершу найгірші» рахує СЕРВЕР (`GetCampaignDocumentsHandler`). Клієнтська копія правила вже була
 * (`isLagging`, `campaignTotals`) і двічі розійшлася з серверною. Тут — лише розкладка вже впорядкованих рядків по
 * секціях і тони.
 */

/**
 * ✎ F-6: документів у періоді ВЗАГАЛІ — сума по проєктах (сервер віддає перелік повним), а не `totals.documents`: ті
 * описують обсяг (проєкт ∩ пошук), і пошук без збігів інакше видавався б за «у періоді немає документів».
 */
export function periodDocuments(page: Pick<CampaignDocuments, 'projects'>): number {
  return page.projects.reduce((sum, project) => sum + project.documents, 0);
}

/** Як групувати рядки. «Site» макета в ECR немає (сутності майданчика немає) — замість нього тип звіту (шаблон). */
export type CampaignGrouping = 'project' | 'template' | 'actor';

/** Етап смуги потоку — стан аркуша. */
export type SheetStage = 'Rejected' | 'Draft' | 'Submitted' | 'Approved';

type LocalizedText = components['schemas']['LocalizedText'];

/** Секція переліку. */
export interface CampaignGroup {
  readonly key: string;
  readonly kind: CampaignGrouping;
  readonly project: CampaignProjectRow | null;
  readonly templateName: LocalizedText | null;
  readonly actor: CampaignActor | null;
  /** Імена тих, хто має діяти, по всіх рядках секції (B2), без повторів. */
  readonly names: readonly string[];
  readonly rows: readonly CampaignDocumentRow[];
  readonly overdue: number;
  readonly atRisk: number;
}

/**
 * Тон класу уваги: прострочений і «відхилено/повернуто» — `danger`, під ризиком — `warning`, решта — нейтральні
 * (`L3`: колір лише у проблеми).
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

/** Серверний фільтр етапу смуги; `null` — етап не фільтрує (затверджені — це чип «Approved»). */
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

/** Ключ секції рядка. */
function keyOf(row: CampaignDocumentRow, grouping: CampaignGrouping): string {
  switch (grouping) {
    case 'project':
      return `p:${String(row.projectId)}`;
    case 'template':
      return `t:${row.templateId === null ? '-' : String(row.templateId)}`;
    case 'actor':
      // Роль і ті самі люди — одна секція: «кого підганяти» (B2).
      return `a:${row.nextStep?.actor ?? '-'}|${(row.nextStep?.names ?? []).join(', ')}`;
  }
}

/**
 * Рядки сторінки → секції.
 *
 * ⚠ Порядок секцій — за першою появою в серверному порядку (найгірший документ першої секції — найгірший на
 * сторінці); порядок рядків усередині — серверний, без пересортування.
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
