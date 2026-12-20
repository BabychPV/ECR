import { EcrApiError, apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';

/**
 * Source catalog item: an AF hierarchy element or its attribute (`ФВ-13.13`).
 *
 * ⚠ An alias of the generated type, not its own declaration (`D-137`): a field the
 * server adds tomorrow must appear here by itself, not diverge silently.
 */
export type SourceCatalogItem = components['schemas']['SourceCatalogItem'];

/** A catalog page; `nextCursor === null` — the page is the last one. */
type SourceCatalogPage = components['schemas']['SourceCatalogPage'];

/**
 * Page size requested by the client.
 *
 * ⚠ The same number as the server's `DefaultLimit`, and we ask for it EXPLICITLY.
 * The server substitutes its own if there is no limit — but then a change of its default
 * would silently change the step of the "show more" button too, i.e. what the person sees.
 */
const CatalogPageLimit = 50;

/**
 * One catalog level.
 *
 * ⛔ All three fields are REQUIRED and accept "empty" as an explicit `null`. Under
 * `exactOptionalPropertyTypes` an optional field and a field with the value
 * `undefined` are different things, and `path` would be lost precisely on this difference: a call
 * without it returns the ROOTS, not the child nodes, and the error would look like
 * "the source does not return children", not like a client defect.
 */
interface CatalogQuery {
  /** Path of the parent element; `null` — the root level. */
  readonly path: string | null;

  /** Search string; empty — no filter. */
  readonly search: string;

  /** Cursor from the previous page; `null` — the first page. */
  readonly cursor: string | null;
}

/**
 * Reads a page of the source's name catalog.
 *
 * ⛔ The address is written IN FULL as one literal — the same technique as in
 * `dataSourceApi.ts`: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * looks for the literal `/api/v1/…`, and an address assembled from parts does not exist for it.
 */
export function fetchSourceCatalog(
  dataSourceId: number,
  query: CatalogQuery,
): Promise<SourceCatalogPage> {
  const params = new URLSearchParams({ limit: String(CatalogPageLimit) });

  if (query.path !== null && query.path.length > 0) params.set('path', query.path);
  if (query.search.length > 0) params.set('search', query.search);
  if (query.cursor !== null && query.cursor.length > 0) params.set('cursor', query.cursor);

  return apiFetch<SourceCatalogPage>(
    `/api/v1/data-sources/${dataSourceId}/catalog?${params.toString()}`,
  );
}

/** The right without which the catalog is not read (the same one the server requires). */
export const CatalogPermission = 'Integration.Manage';

/** "The source is unavailable or did not respond in time" — the same code as in `ErrorCodes.cs`. */
const SourceUnavailableCode = 'ECR-INT-0503';

/** "The source refused authentication" — the same code as in `ErrorCodes.cs`. */
const SourceAuthRefusedCode = 'ECR-INT-0502';

/**
 * Whether this is a failure the SOURCE is responsible for, not the form.
 *
 * ⛔ The difference is not cosmetic. `503`/`502` mean "a foreign system is silent right now":
 * this cannot be fixed in a field, and showing such a failure under the path field would tell
 * the person "you entered the wrong thing". The right answer is a separate state with the cause and a
 * "retry" button, while the rest of the form stays usable: the path can be typed
 * by hand, and a mapping can be created too.
 *
 * ⚠ The branch is by CODE, not by status: a `503` from a proxy or gateway does not carry our
 * code and is an ordinary request failure (`ErrorAlert` with correlation).
 */
export function isSourceOutage(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return false;

  const code = error.problem.errorCode;

  return code === SourceUnavailableCode || code === SourceAuthRefusedCode;
}

/** Whether the catalog item is an attribute, i.e. a leaf node that is actually mapped. */
export function isAttribute(item: SourceCatalogItem): boolean {
  return item.kind === 'Attribute';
}

/**
 * PI-FLOW-A (`D-597`): catalog item kinds. A flat catalog gives only `Element`/`Attribute`; the hierarchical
 * PI SQL Client — also element templates, template attributes, views and event templates (human Q1 09.12).
 */
export type CatalogKind =
  | 'ElementTemplate'
  | 'TemplateAttribute'
  | 'TemplateView'
  | 'EventTemplate'
  | 'Element'
  | 'Attribute'
  /** Only for saved entities (`ext.SourceEntity.Kind`); the catalog does not return these kinds. */
  | 'EventTemplateAttribute'
  | 'Unclassified';

/** Marker item "first N shown" (`kind = Truncated`, `code = ?truncated`, `displayName` = the number shown). */
export function isTruncatedMarker(item: SourceCatalogItem): boolean {
  return item.kind === 'Truncated';
}

const KnownKinds: readonly string[] = [
  'ElementTemplate',
  'TemplateAttribute',
  'TemplateView',
  'EventTemplate',
  'Element',
  'Attribute',
];

/** Item kind; an unknown string from the server is read as an element (as it was before PI-FLOW-A). */
export function catalogKind(item: SourceCatalogItem): CatalogKind {
  return KnownKinds.includes(item.kind) ? (item.kind as CatalogKind) : 'Element';
}

/** Whether the item has a child level ("Open"): an element template or an element with a path. */
export function isNavigable(item: SourceCatalogItem): boolean {
  if (isTruncatedMarker(item)) return false;
  const kind = catalogKind(item);

  return (kind === 'ElementTemplate' || kind === 'Element') && item.path !== null && item.path.length > 0;
}

/**
 * Whether the item can be created as a collection entity now (PI-FLOW-A).
 *
 * ✎ ui2: an element template can now be created too (and "Open"). A template attribute — only when the connection already has an entity
 * of this template (`templateAttributeOwner`). ✎ PI-FLOW-C2: a view can be created too — the sync reads its rows (AC-7).
 */
export function isChoosable(item: SourceCatalogItem): boolean {
  if (isTruncatedMarker(item)) return false;
  const kind = catalogKind(item);

  return (
    kind === 'Element' || kind === 'Attribute' || kind === 'EventTemplate' || kind === 'ElementTemplate' || kind === 'TemplateView'
  );
}

/**
 * Kind label (translated).
 *
 * ⚠ Every `t()` with a literal: the guard `EndpointCoverageTests` must see the keys in the text, not in a variable.
 */
export function catalogKindLabel(kind: CatalogKind): string {
  switch (kind) {
    case 'ElementTemplate':
      return t('piflow.kindElementTemplate');
    case 'TemplateAttribute':
      return t('piflow.kindTemplateAttribute');
    case 'TemplateView':
      return t('piflow.kindTemplateView');
    case 'EventTemplate':
      return t('piflow.kindEventTemplate');
    case 'Element':
      return t('piflow.kindElement');
    case 'Attribute':
      return t('piflow.kindAttribute');
    case 'EventTemplateAttribute':
      return t('piflow.kindEventTemplateAttribute');
    case 'Unclassified':
      return t('piflow.kindUnclassified');
  }
}

/** Hint "what the kind means" (translated). */
export function catalogKindHint(kind: CatalogKind): string {
  switch (kind) {
    case 'ElementTemplate':
      return t('piflow.kindElementTemplateHint');
    case 'TemplateAttribute':
      return t('piflow.kindTemplateAttributeHint');
    case 'TemplateView':
      return t('piflow.kindTemplateViewHint');
    case 'EventTemplate':
      return t('piflow.kindEventTemplateHint');
    case 'Element':
      return t('piflow.kindElementHint');
    case 'Attribute':
      return t('piflow.kindAttributeHint');
    case 'EventTemplateAttribute':
      return t('piflow.kindEventTemplateAttributeHint');
    case 'Unclassified':
      return t('piflow.kindUnclassifiedHint');
  }
}

/** Template name for a template attribute: code `Template|Attribute` → `Template`; `null` — for a code without `|`. */
export function templateNameOf(item: SourceCatalogItem): string | null {
  const separator = item.code.indexOf('|');

  return separator > 0 ? item.code.slice(0, separator) : null;
}

/** Item label: the description from the source, and if there is none — the name. */
export function catalogLabel(item: SourceCatalogItem): string {
  return item.displayName !== null && item.displayName.length > 0 ? item.displayName : item.code;
}

/**
 * What exactly is put into the mapping's source path field.
 *
 * ⚠ Assumption (named in the PR description): the FULL path goes into the form, not just the name.
 * `MappingPreview.unmappedSourceFields` compares `sourcePath`, so gaps
 * are counted by path; a short name put in would match a source field
 * only by chance. The name remains a fallback for the case when the source
 * did not name a path.
 */
export function catalogValueOf(item: SourceCatalogItem): string {
  return item.path !== null && item.path.length > 0 ? item.path : item.code;
}

const EntityKinds: ReadonlySet<string> = new Set<CatalogKind>([
  'ElementTemplate',
  'TemplateAttribute',
  'TemplateView',
  'EventTemplate',
  'Element',
  'Attribute',
  'EventTemplateAttribute',
  'Unclassified',
]);

/**
 * PI-FLOW-B (`D-600`): label of a saved collection entity — "kind · owner › code" (no owner — "kind · code"). An unknown
 * kind is read as an element (as it was before `D-597`).
 */
export function sourceEntityLabel(kind: string | null | undefined, ownerCode: string | null | undefined, code: string): string {
  const label = catalogKindLabel(kind !== null && kind !== undefined && EntityKinds.has(kind) ? (kind as CatalogKind) : 'Element');

  return ownerCode !== null && ownerCode !== undefined && ownerCode.length > 0 ? `${label} · ${ownerCode} › ${code}` : `${label} · ${code}`;
}
