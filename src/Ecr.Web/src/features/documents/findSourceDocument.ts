import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { listDocuments } from '@/features/documents/api';

type DocumentSummary = components['schemas']['DocumentSummary'];
type DocumentSourceTemplate = components['schemas']['DocumentSourceTemplateDto'];

/**
 * ✎ no-hardcode-templates PR9d (людина 14.12: «надалі ми не маємо мати хардкоду»): шаблони-джерела документа — з сервера
 * (ребра `DOCVALUE` графа залежностей), а не код шаблону в клієнті. За Id шаблону; порожньо — документ джерел не читає.
 */
async function sourceTemplatesOf(documentId: number): Promise<string[]> {
  const templates = await apiFetch<DocumentSourceTemplate[]>(
    `/api/v1/documents/${String(documentId)}/source-templates`,
  );

  return templates.map((template) => template.templateCode);
}

/** ✎ B109: розмір сторінки запиту — стеля сервера; документів HSE400 за рік зазвичай одиниці, тож це один запит. */
const PageSize = 500;

/**
 * ✎ B93 (c): який документ року відкрити, коли їх кілька, — явне правило, а не порядок переліку:
 * 1) не сам поточний документ; 2) спершу документ, що має період панелі (`periodStates` містить `periodKey` — перехід
 * відкриває саме цей період); 3) далі найменший Id (найстаріший документ року). Проєкт поточного документа перевіряється
 * першим ще до цього правила (див. `findSourceDocument`), рік — фільтр сервера `year`.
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

/** Усі видимі документи шаблону року — фільтр сервера `templateCode` (зазвичай одна сторінка, отже один запит). */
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
 * ✎ B78 F13 P3-2: документ HSE400 для «Відкрити HSE400» — за КОДОМ ШАБЛОНУ, а не першим збігом пошуку «HSE400».
 *
 * ✎ B109: ОДИН запит `GET /documents?year=&templateCode=HSE400` замість шкал проєктів порціями (B93 b): сервер бере
 * версію шаблону, ЧИННУ в році (остання з `fromPeriodKey` ≤ кінця року, D-511), і шаблон самого документа, у межах
 * видимості читача. Правило вибору незмінне (D-511): спершу проєкт поточного документа, далі решта; у межах кожного —
 * `pickDocument` (не поточний → з періодом панелі → найменший Id).
 *
 * ✎ no-hardcode-templates PR9d: шаблон — не константа клієнта, а шаблони-джерела документа з сервера
 * (`GET /documents/{id}/source-templates`, ребра `DOCVALUE`); кілька — за порядком сервера, перший із документом.
 * ✎ PR11 (огляд L #1286): причина розрахунку знає СВІЙ шаблон-джерело (`sourceTemplateCode` помилки) — тоді шукається
 * лише документ цього шаблону, без запиту переліку джерел і без підміни іншим джерелом.
 *
 * @param periodKey Період панелі — перевага документу з цим періодом (`pickDocument`); `null` — без переваги.
 * @param templateCode Шаблон-джерело причини (з сервера); `null` — усі джерела документа за порядком сервера.
 * @returns Id документа; `null` — такого документа немає (або він читачеві невидимий, або джерел немає). Відмова API —
 * виняток.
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
