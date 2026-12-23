import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { listDocuments } from '@/features/documents/documentListApi';

type DocumentSummary = components['schemas']['DocumentSummary'];
type DocumentSourceTemplate = components['schemas']['DocumentSourceTemplateDto'];

/**
 * ✎ no-hardcode-templates PR9d (human 14.12: "going forward we must have no hardcode"): the source templates of a document — from the server
 * (`DOCVALUE` edges of the dependency graph), not a template code in the client. By template Id; empty — the document reads no sources.
 */
async function sourceTemplatesOf(documentId: number): Promise<string[]> {
  const templates = await apiFetch<DocumentSourceTemplate[]>(
    `/api/v1/documents/${String(documentId)}/source-templates`,
  );

  return templates.map((template) => template.templateCode);
}

/** ✎ B109: request page size — the server ceiling; HSE400 documents per year are usually a handful, so this is one request. */
const PageSize = 500;

/**
 * ✎ B93 (c): which document of the year to open when there are several — an explicit rule, not list order:
 * 1) not the current document itself; 2) first a document that has the panel period (`periodStates` contains `periodKey` — the jump
 * opens exactly this period); 3) then the smallest Id (the oldest document of the year). The project of the current document is checked
 * first, even before this rule (see `findSourceDocument`), the year — the server filter `year`.
 */
function pickDocument(
  items: readonly Pick<DocumentSummary, 'id' | 'periodStates'>[],
  currentDocumentId: number,
  periodKey: number | null,
): number | null {
  const candidates = items.filter((item) => item.id !== currentDocumentId);
  if (candidates.length === 0) return null;

  const withPeriod = periodKey === null
    ? []
    : candidates.filter((item) => (item.periodStates ?? []).some((state) => state.periodKey === periodKey));
  const pool = withPeriod.length > 0 ? withPeriod : candidates;

  return Math.min(...pool.map((item) => item.id));
}

/** All visible documents of the year's template — the server filter `templateCode` (usually one page, hence one request). */
async function documentsOf(templateCode: string, year: number): Promise<DocumentSummary[]> {
  const items: DocumentSummary[] = [];
  let cursor: string | null = null;
  do {
    const page = await listDocuments({ periodKey: null, year, templateCode, limit: PageSize, cursor });
    items.push(...page.items);
    cursor = page.nextCursor ?? null;
  } while (cursor !== null);

  return items;
}

/**
 * ✎ B78 F13 P3-2: the HSE400 document for "Open HSE400" — by TEMPLATE CODE, not the first match of the "HSE400" search.
 *
 * ✎ B109: ONE request `GET /documents?year=&templateCode=HSE400` instead of project scales in portions (B93 b): the server takes
 * the template version IN FORCE in the year (the last with `fromPeriodKey` ≤ end of year, D-511) and the template of the document itself, within
 * the reader's visibility. The selection rule is unchanged (D-511): first the project of the current document, then the rest; within each —
 * `pickDocument` (not current → with the panel period → smallest Id).
 *
 * ✎ no-hardcode-templates PR9d: the template is not a client constant but the document's source templates from the server
 * (`GET /documents/{id}/source-templates`, `DOCVALUE` edges); several — in server order, the first with a document.
 * ✎ PR11 (review L #1286): a calculation cause knows ITS source template (`sourceTemplateCode` of the error) — then only
 * a document of this template is searched, without a request for the list of sources and without substituting another source.
 *
 * @param periodKey Panel period — preference for the document with this period (`pickDocument`); `null` — no preference.
 * @param templateCode The cause's source template (from the server); `null` — all sources of the document in server order.
 * @returns Document Id; `null` — there is no such document (or it is invisible to the reader, or there are no sources). An API refusal is
 * an exception.
 */
export async function findSourceDocument(
  currentProjectId: number | null,
  year: number,
  currentDocumentId: number,
  periodKey: number | null = null,
  templateCode: string | null = null,
): Promise<number | null> {
  const templates = templateCode !== null && templateCode !== '' ? [templateCode] : await sourceTemplatesOf(currentDocumentId);
  for (const sourceTemplate of templates) {
    const documents = await documentsOf(sourceTemplate, year);

    if (currentProjectId !== null) {
      const own = pickDocument(
        documents.filter((document) => document.projectId === currentProjectId), currentDocumentId, periodKey,
      );
      if (own !== null) return own;
    }

    const any = pickDocument(documents, currentDocumentId, periodKey);
    if (any !== null) return any;
  }

  return null;
}
