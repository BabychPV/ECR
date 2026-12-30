import { Suspense, useEffect, useLayoutEffect, useMemo, useRef, useState, type JSX } from 'react';
import { createPortal } from 'react-dom';
import { publishHeaderRow, useHeadSlot } from './header/headSlots';
import { publishRequiredHeader } from './header/headSignals';
import {
  Alert,
  Badge,
  Button,
  Checkbox,
  Collapse,
  Group,
  List,
  Select,
  Stack,
  Text,
  TextInput,
  Title,
  UnstyledButton,
} from '@mantine/core';
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { refuseWhileMoving } from '@/shared/polling/movingReads';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { RegistryEntryDto, UnitRef } from '@/api/types';
import { coerce } from '@/features/grid/edits';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { followRecalculation, useRecalculationStatus } from '@/features/grid/useCellPatch';
import { RecalculatedLine } from './calcStatus/RecalculatedLine';
import { cellText, sameCellValue, sameDateValue } from '@/features/grid/cellValue';
import { can, useSession } from '@/shared/session/useSession';
import { lookupCellDisplay } from '@/features/grid/LookupCellEditor';
import { unlistedIdsOf, useUnlistedLookupLabels } from '@/features/grid/unlistedLookupEntries';
import { unitCellDisplay } from '@/features/grid/UnitCellEditor';
import { findUnit, unitChoices } from '@/features/units/unitChoice';
import { formatDateOnly, parseDateOnly, todayDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { ComparedValue, sentenceWithValues } from '@/shared/ui/ComparedValue';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { partFilter } from '@/shared/ui/listPart';
import { showDone, showWarning } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { headerFieldRefusal } from './headerFieldRefusal';
import { HeaderPermitSection } from '@/features/permits/history/HeaderPermitSection';
import { LookupEntriesStaleTimeMs } from '@/features/registries/lookupEntriesStaleTime';
import { entryLabelsOf } from '@/features/registries/lookupEntryLabels';
import { useLookupTargetsSource } from '@/features/registries/lookupTargets';
import { usesDocumentWindow } from '@/features/registries/lookupTargetOptions';
import {
  bilingualLabel,
  ContractOrder,
  contractKeyOf,
  isContractReadOnly,
  splitContractFields,
  type ContractKey,
} from './contractSection';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * Document header: template-version fields together with the current values
 * (contract from the server session, `schema.d.ts`).
 *
 * ⛔ The field definitions (which fields a template version has) are created and edited
 * by ANOTHER session — the admin editor over `GET/PUT …/template-versions/{id}
 * /header-fields` (parallel task). This file only CONSUMES the values of a
 * SPECIFIC document via `GET/PATCH …/documents/{id}/header` and does not know
 * the version structure directly.
 *
 * ✎ A `Lookup` field is now shown and edited with a full picker
 * (`Select`), not the raw `ValueRegistryEntryId` number: the server (`4f167396`)
 * started filling `DocumentHeaderFieldDto.lookupRegistryDefId`, and the client
 * resolves the human name of the selected entry the SAME way as already works for
 * Lookup CELLS of the grid (`DocumentGrid.tsx` + `LookupCellEditor.ts`, the
 * registry-lookup directive, PR A4): `GET /api/v1/registries` (ID → code), then
 * `GET /api/v1/registries/{code}/entries` (code → entries), and `entry.display`
 * as the label. `lookupCellDisplay` (same file, only READ from here,
 * not edited — a task condition) gives the same fallback to the raw identifier
 * for an entry that is no longer in the registry.
 *
 * ⚠ `lookupRegistryDefId` is still formally `null`-optional in the contract
 * (the field is not Lookup, or Lookup without a registry) — it degrades defensively to the old
 * behaviour: the raw number as text (below, `HeaderFieldInput`).
 */

type DocumentHeaderDto = components['schemas']['DocumentHeaderDto'];
type DocumentHeaderField = components['schemas']['DocumentHeaderFieldDto'];
type PatchHeaderField = components['schemas']['PatchHeaderField'];
type HeaderRecalculationJob = components['schemas']['HeaderRecalculationJobDto'];

/**
 * B35 W-2: which of the tasks queued by a header edit to show the status "recalculating / recalculated" for.
 * The task of the period the page shows; without it (or without a task for it) — the last queued one: a header edit
 * recalculates all open periods of the document (yearly HSE401 — up to 12), while there is one status row.
 * `null` — nothing queued, and the status of the previous edit fades (as in the grid, `BE-05`).
 */
function shownRecalculationJob(
  jobs: readonly HeaderRecalculationJob[] | null | undefined,
  periodKey: number | undefined,
): string | null {
  const usable = (jobs ?? []).filter((job) => job.jobId.length > 0);
  const own = periodKey === undefined ? undefined : usable.find((job) => job.periodKey === periodKey);

  return (own ?? usable.at(-1))?.jobId ?? null;
}

/** /** How many items of a header Lookup field are shown at once (C1-04). */
const LookupOptionsLimit = 50;
const LookupOptionsFilter = partFilter(LookupOptionsLimit);

/** /** Stable reference to an empty list — a field without a registry (still
 * loading / none) does not get a new array on every render. */
const EmptyLookupEntries: readonly RegistryEntryDto[] = [];

/** /** The date field is loaded via `import()`, the same technique as `pages/admin/PeriodsPage.tsx`.
 *
 * ⛔ `@mantine/dates` pulls in `dayjs`; the panel is already lazy (loaded with
 * `React.lazy` in `DocumentPage.tsx`), but a static import of this module
 * inside it would mean the date is loaded together with the rest of the panel for
 * EVERY document — even one that has no date among its header fields
 * at all. */
const DateInput = lazyPart(async () => {
  const module = await import('@/shared/dates/DateInputWithStyles');

  return { default: module.DateInput };
});

/** /** Document header: `GET /api/v1/documents/{id}/header` (`Document.View` permission). */
function documentHeader(documentId: number): Promise<DocumentHeaderDto> {
  return apiFetch<DocumentHeaderDto>(`/api/v1/documents/${String(documentId)}/header`);
}

/**
 * Header write: `PATCH /api/v1/documents/{id}/header` — a `Write` grant on
 * the document's project, without a separate functional permission (like `PATCH …/cells`).
 *
 * ⛔ `baseVersion` — the version from THAT `GET` the person edited on (C2). Without it the
 * server rejects with `422`, and with a stale one — `409 ECR-DOC-0409`: two header
 * edits no longer silently overwrite each other.
 */
async function patchDocumentHeader(
  documentId: number,
  fields: readonly PatchHeaderField[],
  baseVersion: string,
  templateVersionId: number | null,
): Promise<DocumentHeaderDto> {
  refuseWhileMoving(documentId);
  return apiFetch<DocumentHeaderDto>(`/api/v1/documents/${String(documentId)}/header`, {
    method: 'PATCH',
    body: JSON.stringify({
      fields: [...fields],
      baseVersion,
      ...(templateVersionId === null ? {} : { templateVersionId }),
    } satisfies components['schemas']['PatchDocumentHeaderRequest']),
  });
}

/**
 * Draft of one field: for `Bool`/`Date` — the value in the contract domain
 * (`boolean | null`, `string | null`); for the other types — the RAW TEXT of the
 * input field, before coercion (`coerce`, `features/grid/edits.ts`, — the same
 * sink as for editing a grid cell of the same type).
 *
 * ⚠ Text, not the coerced value: coercion on every keystroke
 * would make a `Decimal` field lose intermediate input ("1." is not a number yet) —
 * the same argument as for grid cells (`edits.ts`, `captureEdit`
 * coerces only when the edit is CAPTURED, not on every character).
 */
type Draft = Record<string, unknown>;

function draftOf(fields: readonly DocumentHeaderField[]): Draft {
  const draft: Draft = {};

  for (const field of fields) {
    if (field.dataType === 'Bool') {
      draft[field.code] = field.value === true ? true : field.value === false ? false : null;
    } else if (field.dataType === 'Date') {
      draft[field.code] = typeof field.value === 'string' ? field.value : null;
    } else {
      draft[field.code] = cellText(field.value);
    }
  }

  return draft;
}

/** /** A field draft — to a value in the contract domain (what goes into PATCH and into comparison). */
function effectiveValueOf(field: DocumentHeaderField, raw: unknown): unknown {
  if (field.dataType === 'Bool' || field.dataType === 'Date') return raw;

  return coerce(typeof raw === 'string' ? raw : '', field.dataType);
}

/**
 * Whether the field value has really changed.
 *
 * ⛔ The empty string and `null` are merged ON PURPOSE: `DocumentHeaderFieldDto.value`
 * itself does not distinguish "not filled yet" from "explicitly cleared" (contract comment), and
 * the initial draft of a text field without a value is the empty string
 * (`cellText(null) === ''`). Without this merge an untouched empty field
 * would count as "changed" on every opening of the panel.
 */
function sameHeaderValue(field: DocumentHeaderField, a: unknown, b: unknown): boolean {
  const normalize = (value: unknown): unknown => (value === '' ? null : value);

  // ⚠ T7-01: the server returns `Date` as `2026-10-07T00:00:00`, while the field returns `2026-10-07` — the
  // same date (the same `sameDateValue` as for grid cells), otherwise re-selecting the
  // same day would mark the header as changed.
  if (field.dataType === 'Date') return sameDateValue(normalize(a), normalize(b));

  return sameCellValue(normalize(a), normalize(b));
}

/**
 * A header field changed by BOTH — the person in the draft and someone else on the server — and
 * differently (`D1-04`). Values are in the draft form (`draftOf`): that is how the input shows them
 * and how "Take current" returns them.
 */
interface HeaderConflict {
  readonly code: string;
  readonly mine: unknown;
  readonly theirs: unknown;
}

/**
 * Merge after `409` (`D1-04`): the server's current values are the base, the person's edits are
 * on top of them, and fields changed differently by both are a separate list.
 *
 * @param base The fields the person started editing from (the old reference point).
 * @param fresh The server's current fields.
 * @param mine The person's draft.
 */
function mergeAfterConflict(
  base: readonly DocumentHeaderField[],
  fresh: readonly DocumentHeaderField[],
  mine: Draft,
): { draft: Draft; conflicts: HeaderConflict[]; gone: DocumentHeaderField[] } {
  const baseByCode = new Map(base.map((field) => [field.code, field] as const));
  const freshDraft = draftOf(fresh);
  const draft: Draft = { ...freshDraft };
  const conflicts: HeaderConflict[] = [];

  for (const field of fresh) {
    const was = baseByCode.get(field.code);
    if (was === undefined) continue;

    const myValue = effectiveValueOf(field, mine[field.code]);

    // The person did not change the field — it follows the server.
    if (sameHeaderValue(field, myValue, was.value)) continue;

    draft[field.code] = mine[field.code];

    const changedByThem = !sameHeaderValue(field, field.value, was.value);
    if (changedByThem && !sameHeaderValue(field, myValue, field.value)) {
      conflicts.push({ code: field.code, mine: mine[field.code], theirs: freshDraft[field.code] });
    }
  }

  // Changed by the person, but the header has no such field any more (the project was moved to another version): it has no place in the form.
  const kept = new Set(fresh.map((field) => field.code));
  const gone = base.filter((field) => !kept.has(field.code) && !sameHeaderValue(field, effectiveValueOf(field, mine[field.code]), field.value));

  return { draft, conflicts, gone };
}

/** /** A field value in a conflict row: empty — as a word, not as an empty space. */
function conflictValueText(
  field: DocumentHeaderField,
  raw: unknown,
  readable: (field: DocumentHeaderField, value: unknown) => string | null,
): string {
  if (field.dataType === 'Bool') {
    if (raw === true) return t('document.header.conflictYes');
    if (raw === false) return t('document.header.conflictNo');
  }

  if (raw === null || raw === undefined || raw === '') return t('document.header.conflictNoValue');

  if (field.dataType === 'Lookup' || field.dataType === 'Unit') {
    const name = readable(field, String(raw));
    if (name !== null) return name;
  }

  return typeof raw === 'string' || typeof raw === 'number' ? String(raw) : cellText(raw);
}

/** /** Body of `PatchHeaderField` for one changed field. */
function patchFieldOf(field: DocumentHeaderField, value: unknown): PatchHeaderField {
  return value === null
    ? { code: field.code, isEmpty: true, value: null }
    : { code: field.code, isEmpty: false, value };
}

/**
 * Fields from the response — guarded against any shape other than the expected one.
 *
 * ⛔ Not pedantry: in the client's TEST stubs the URL `…/documents/{id}/header`
 * is a substring of the existing `url.includes('…/documents/{id}')`
 * (`DocumentPage.staleValidation.test.tsx` and probably other page files
 * that mock fetch the same way), so an unmocked header request silently
 * gets a `DocumentSummary` body — an object WITHOUT `fields`. `for…of undefined`
 * broke the whole `DocumentPage` with no error boundary (found by a full run of
 * `npm test`, not by the panel's own test — it mocks `/header` explicitly). Editing
 * every foreign test file outside the allowed list is forbidden by the
 * task conditions; the guard here is the single place that heals all such files at once.
 */
function fieldsOf(dto: DocumentHeaderDto | null | undefined): readonly DocumentHeaderField[] {
  return dto !== null && dto !== undefined && Array.isArray(dto.fields) ? dto.fields : [];
}

/** /** Header identifier in the unsaved-changes source registry (`unsavedSources.ts`). */
const HeaderUnsavedSourceId = 'document-header';

/**
 * Save a changed header on exit (`UnsavedGuard`) and wait for the result.
 *
 * ⚠ The same semantics as the grid's `flush` (`autosave.ts`): `true` — nothing
 * unsaved is left; `false` — something is left (server refusal, in particular
 * `422` on an invalid field, `409`, or `timeoutMs` ran out). On `false`
 * the guard shows the "unsaved changes" dialog instead of silently proceeding.
 */
async function flushHeaderDraft(
  current: {
    readonly dirtyPatch: readonly PatchHeaderField[];
    readonly saveAsync: (fields: readonly PatchHeaderField[]) => Promise<DocumentHeaderDto>;
  },
  timeoutMs: number,
): Promise<boolean> {
  if (current.dirtyPatch.length === 0) return true;

  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<boolean>((resolve) => {
    timer = setTimeout(() => resolve(false), timeoutMs);
  });

  try {
    return await Promise.race([
      current.saveAsync(current.dirtyPatch).then(
        () => true,
        () => false,
      ),
      timeout,
    ]);
  } finally {
    clearTimeout(timer);
  }
}

export interface DocumentHeaderPanelProps {
  /** /** The document whose header we show. */
  readonly documentId: number;

  /**
   * The same `Write` grant on the project with which the server accepts `PATCH …/header` —
   * without a separate functional permission, a mirror of `hasProjectWriteGrant`
   * (`BusinessKeyChangeAction.tsx`), which the server computes through
   * `IAccessDecisionService` for `PATCH …/cells`.
   */
  readonly canEdit: boolean;

  /**
   * ✎ UI-16: a collapsed section with a summary of values in the heading (KIT §1 item 4,
   * §6.7 `E.Collapsible`). The document page enables it; by default the
   * panel is expanded, as before.
   */
  readonly collapsible?: boolean;

  /**
   * ✎ RC15-A: the document's BusinessKey — "File Number" of the "Contract" section. Not a header field,
   * read-only; without it there is no File Number row in the section.
   */
  readonly businessKey?: string;

  /** /** ✎ RC15-A: the document's template version — "Version" of the "Contract" section, read-only. */
  readonly templateVersion?: string | undefined;

  /** /** ✎ B74 P4 (D-576): the document's template code — "Template" of the "Contract" section, read-only. */
  readonly templateCode?: string | undefined;

  /**
   * ✎ RC16-Z35: the person ran document validation (Validate) — empty required fields
   * are highlighted with an error immediately, without waiting for each one to be visited.
   */
  readonly showRequiredErrors?: boolean;
  /** /** Counter of "open the header" requests (click on a header finding in Issues): growth expands the section. */
  readonly openRequest?: number | undefined;
  /**
   * Feature (j) Ship 2 (jh1): the period the page shows (`YYYYMM`). With it, a header permit field shows its permit
   * history and «Add permit from date…» (a mid-month change makes the relying tables split the month).
   */
  readonly periodKey?: number | undefined;
}

/**
 * Document header panel on `DocumentPage.tsx`: values of the template
 * version fields (`GET …/header`) with the ability to edit (`PATCH …/header`).
 *
 * ⛔ An empty field list is NOT an error (contract comment), but "this
 * document has no header": the panel is then not drawn AT ALL, rather than showing
 * an empty card with a heading and no fields (`D15-06`).
 */
const FieldBoxStyle = { display: 'contents' } as const;

export function DocumentHeaderPanel({
  documentId,
  canEdit,
  collapsible = false,
  businessKey,
  templateVersion,
  templateCode,
  showRequiredErrors = false,
  openRequest,
  periodKey,
}: DocumentHeaderPanelProps): JSX.Element | null {
  const queryClient = useQueryClient();
  // ✎ doc-header-redesign: the collapsed "Document header" is a button in the header's "Next step" row; the body expands here.
  const toggleSlot = useHeadSlot('header');
  // ✎ RC16-Z35: fields the person has already left (blur) — the "required" error appears after that.
  const [touched, setTouched] = useState<ReadonlySet<string>>(() => new Set());
  const markTouched = (code: string): void =>
    setTouched((current) => (current.has(code) ? current : new Set(current).add(code)));

  const header = useQuery({
    queryKey: ['document-header', documentId],
    queryFn: () => documentHeader(documentId),
  });

  // ⛔ The same resolution as `DocumentGrid.tsx` for the grid's Lookup columns
  // (registry-lookup directive, PR A4): `lookupRegistryDefId` is the ID
  // of a registry, while entries are addressed by CODE (`GET …/registries/{code}/entries`),
  // so resolution takes two steps — the registry list (ID → code) once,
  // then one entries request PER REGISTRY (several header fields may
  // share the same registry).
  const lookupRegistryDefIds = useMemo(
    () => [
      ...new Set(
        fieldsOf(header.data)
          .filter(
            (field) =>
              field.dataType === 'Lookup' &&
              field.lookupRegistryDefId !== null &&
              field.lookupRegistryDefId !== undefined,
          )
          .map((field) => field.lookupRegistryDefId as number),
      ),
    ],
    [header.data],
  );

  // ⛔ Registries are read via `Registry.View`. There is no global permission — we ask for the targets of THIS very document: a permission from a project role
  // (deputy) is known only to the server. If not granted — the Lookup value is shown as neutral text without an id and without a banner.
  // Profile still in flight — no requests; profile failed to load — behaviour as before (allowed).
  const session = useSession();
  const registryAccess: 'pending' | 'yes' | 'no' = session.isPending
    ? 'pending'
    : session.data === undefined || can(session.data, 'Registry.View')
      ? 'yes'
      : 'no';

  // ✎ Permits: a header field may point to a permit-type header (`PRM_<TYPE>`) — the ordinary registry list
  // hides it, so id → code is resolved through the Lookup targets (`includePermitHeaders`).
  const { query: lookupTargets, accessDocumentId } = useLookupTargetsSource(documentId);
  const registriesList = useQuery({
    ...lookupTargets,
    enabled: lookupRegistryDefIds.length > 0 && registryAccess !== 'pending',
  });

  const lookupRegistryCodes = useMemo(() => {
    const byId = new Map(
      (registriesList.data ?? []).map((registry) => [registry.id, registry] as const),
    );
    return lookupRegistryDefIds
      .map((id) => {
        const registry = byId.get(id);
        return {
          id,
          code: registry?.code,
          isTemporal: registry?.isTemporal ?? false,
          inProjectWindow: registry !== undefined && usesDocumentWindow(registry),
        };
      })
      .filter(
        (entry): entry is { id: number; code: string; isTemporal: boolean; inProjectWindow: boolean } =>
          entry.code !== undefined,
      );
  }, [lookupRegistryDefIds, registriesList.data]);

  /** /** Without a permission on the field's registry (neither global nor from a project role): no name, the id is not shown (also while the document targets are in flight). */
  const lookupDenied = (field: DocumentHeaderField): boolean =>
    registryAccess === 'no' && !lookupRegistryCodes.some((registry) => registry.id === field.lookupRegistryDefId);

  /*
   * ⛔ A live-run defect: `GET …/entries` required `asOf` UNCONDITIONALLY, and this
   * picker NEVER sent it — the server (fix in `GetRegistryEntriesHandler.cs`,
   * the same PR) rejected with `422` for EVERY registry, including a
   * non-temporal one. Now `asOf` is sent only for a TEMPORAL registry.
   *
   * ⚠ The date is the CLIENT's today, NOT the document period date. The difference from
   * `DocumentGrid.tsx` (where it is the period end) is not a matter of taste: `DocumentHeaderPanel`
   * receives only `documentId`/`canEdit` (`DocumentHeaderPanelProps` above) —
   * `DocumentPage.tsx` does not pass `periodKey`, and the header endpoint itself
   * (`GET …/documents/{id}/header`) does not accept a period: the header belongs to the
   * DOCUMENT, not to a specific period (unlike the sheet tables,
   * `FR-3.6`). Passing `periodKey` here would mean widening
   * `DocumentPage.tsx` — a file outside this task's allowed list. If the
   * header ever gets a period date — replace it here with one line.
   */
  const lookupAsOf = todayDateOnly();

  const lookupEntriesQueries = useQueries({
    queries: lookupRegistryCodes.map(({ code, isTemporal, inProjectWindow }) => {
      // ✎ Permits: the permit list is in the WINDOW of the document's project (the server takes the bounds from the document): only active and valid
      // for at least a day of the window, as the header save accepts (`ECR-HDR-4223`). Drafts (Draft) are never offered.
      // The same for a type group (`PRMG_*`): its picker is the union of the permits of its composition in the same window. The target kind is the server's `kind`.
      if (inProjectWindow) {
        const permitsUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;

        return {
          queryKey: [...queryKeys.registries.entries(code), 'document', documentId],
          queryFn: () =>
            apiFetch<RegistryEntryDto[]>(`${permitsUrl}?documentId=${String(documentId)}`),
          staleTime: LookupEntriesStaleTimeMs,
        };
      }

      const asOf = isTemporal ? lookupAsOf : null;

      // ⚠ The base path is a SEPARATE template string, without `?asOf=` inside:
      // `EndpointCoverageTests.Кожна_адреса_яку_викликає_клієнт_існує_на_сервері`
      // takes the WHOLE content BETWEEN a pair of quotes as the address — a query string in the same
      // literal would look to it like a separate nonexistent route.
      const baseUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;
      const params = new URLSearchParams();
      if (asOf !== null) params.set('asOf', asOf);
      if (accessDocumentId !== null) params.set('accessDocumentId', String(accessDocumentId));
      const query = params.toString();

      return {
        queryKey: [
          ...queryKeys.registries.entries(code),
          asOf,
          ...(accessDocumentId === null ? [] : ['access', accessDocumentId]),
        ],
        queryFn: () => apiFetch<RegistryEntryDto[]>(query === '' ? baseUrl : `${baseUrl}?${query}`),
        // ⛔ AN-108 / P2-04: the same freshness as in the grid (one key for a non-temporal registry). The default 30 s
        // of this observer re-downloaded the registry (up to 50k entries) on every return to the tab.
        staleTime: LookupEntriesStaleTimeMs,
      };
    }),
  });

  const lookupEntriesByRegistryId = useMemo(() => {
    const map = new Map<number, readonly RegistryEntryDto[]>();
    lookupRegistryCodes.forEach(({ id }, index) => {
      const entries = lookupEntriesQueries[index]?.data;
      if (entries !== undefined) map.set(id, entries);
    });

    return map;
  }, [lookupRegistryCodes, lookupEntriesQueries]);

  // ⚠ Whether a specific field's registry is still loading — separate from the global
  // `registriesList.isPending`, because each registry's entries go in their own request
  // (`lookupEntriesQueries`). A registry that is not among `lookupRegistryCodes`
  // (the registry list finished loading, but the registry ITSELF is absent from it —
  // deleted) is NOT considered "loading": the data is already final, just
  // empty.
  const lookupPendingByRegistryId = useMemo(() => {
    const map = new Map<number, boolean>();
    lookupRegistryCodes.forEach(({ id }, index) => {
      map.set(id, lookupEntriesQueries[index]?.isPending ?? false);
    });

    return map;
  }, [lookupRegistryCodes, lookupEntriesQueries]);

  /*
   * ⚠ The same banner as `DocumentGrid.tsx` for the grid's Lookup columns:
   * a registry refusal is NOT the same as "field without a registry" and not the same as
   * "registry is empty" (the `gridColumns` comment in that file explains why this is a
   * costlier class of error — the header is seen by the operator daily, not by the administrator).
   */
  const lookupTargetsDenied =
    registryAccess === 'no' && registriesList.error instanceof EcrApiError && registriesList.error.problem.status === 403;
  const lookupError =
    lookupRegistryDefIds.length > 0 && registryAccess !== 'pending' && !lookupTargetsDenied
      ? (registriesList.error ?? lookupEntriesQueries.find((query) => query.error !== null)?.error ?? null)
      : null;

  const refetchLookups = (): void => {
    void registriesList.refetch();
    lookupEntriesQueries.forEach((query) => void query.refetch());
  };

  /*
   * ⛔ `R-01`: a `Unit` header field was a text field — `kg` can be typed
   * but not saved: the server expects a unit identifier. The list of units
   * is the same query (`['units']`) as in the grid, and only when such a
   * field really exists.
   */
  const hasUnitFields = fieldsOf(header.data).some((field) => field.dataType === 'Unit');
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled: hasUnitFields,
    staleTime: 60 * 60 * 1000,
  });

  const [draft, setDraft] = useState<Draft>({});

  /*
   * ⛔ Audit U13: the draft reference point is THAT server response on which the
   * person started editing (with its `version`), not just any latest one.
   * Before, the draft was filled only once per document, while "changed" was computed
   * against the LATEST response: a background refetch (window focus) with someone else's
   * edit made an untouched field "changed" — and "Save" silently returned the
   * old value, even with a NEW `baseVersion`, i.e. without `409`.
   */
  const [seed, setSeed] = useState<{
    documentId: number;
    dto: DocumentHeaderDto;
    /** F381: version the draft was typed under, if the form shows another one by now. */
    typedUnder?: number | null;
  } | null>(null);
  const shownVersion = seed?.dto?.templateVersionId ?? null;
  const typedUnder = seed?.typedUnder ?? shownVersion;
  const seedFields = seed !== null && seed.documentId === documentId ? fieldsOf(seed.dto) : [];

  /*
   * A1-02: date fields in which unparsed text was typed. The field does not change its value until the text is a
   * date, so "Save" would write the OLD date next to a refusal under the field — saving is disabled.
   */
  const [invalidDates, setInvalidDates] = useState<ReadonlySet<string>>(() => new Set());
  // ✎ UI-16: expanded manually; forced — see `mustStayOpen` below.
  const [opened, setOpened] = useState(false);
  const lastOpenRequest = useRef(openRequest);
  useEffect(() => {
    if (openRequest === lastOpenRequest.current) return;
    lastOpenRequest.current = openRequest;
    setOpened(true);
    document.querySelector('[data-testid="document-header-panel"]')?.scrollIntoView?.({ block: 'nearest' });
  }, [openRequest]);
  const markInvalidDate = (code: string, invalid: boolean): void =>
    setInvalidDates((current) => {
      if (current.has(code) === invalid) return current;
      const next = new Set(current);
      if (invalid) next.add(code);
      else next.delete(code);
      return next;
    });

  const dirty = seedFields.filter(
    (field) => !sameHeaderValue(field, effectiveValueOf(field, draft[field.code]), field.value),
  );

  // ⚠ Filled on response change, not in an effect (the same technique as
  // `RegistryEntryEditor.tsx`): an effect would give an extra render with an empty
  // draft, and the fields would briefly show empty values.
  //
  // ⛔ A changed draft is NOT overwritten by the refetch response (the same
  // principle as `GrantsPanel.tsx`, U6): otherwise unsaved input would vanish silently.
  // An unchanged one follows the server, to show the current values.
  //
  // ⛔ `fieldsOf` (not the raw `header.data.fields`) — a guard against a response shape
  // the component did not expect: the comment above `fieldsOf` describes why.
  if (
    header.data !== undefined &&
    (seed === null ||
      seed.documentId !== documentId ||
      ((seed.dto !== header.data || seed.typedUnder !== undefined) && dirty.length === 0))
  ) {
    setSeed({ documentId, dto: header.data });
    setDraft(draftOf(fieldsOf(header.data)));
  }

  /*
   * ⛔ AN-104 (`D1-04`): fields the person changed while someone else meanwhile changed
   * DIFFERENTLY (`409` on save). Before, `409` replaced the WHOLE draft with the server's
   * values: what was typed vanished, there was nowhere to compare "mine / current", and the navigation guard
   * (`flushHeaderDraft` → `409`) already saw a "clean" draft and let the person go without a
   * loss counter.
   */
  const [headerConflict, setHeaderConflict] = useState<readonly HeaderConflict[]>([]);

  function adopt(dto: DocumentHeaderDto): void {
    setSeed({ documentId, dto });
    setDraft(draftOf(fieldsOf(dto)));
    setHeaderConflict([]);
  }

  /*
   * ⛔ B35 W-2: a header edit queues a recalculation of every open period (`HDR.*` are read by formulas), and
   * the response used to be silent about the tasks — computed cells on screen stayed old until F9. Now each task
   * is followed by the same background watcher as after a cell edit or import (`followRecalculation`, N-1, W-1): on
   * completion it rereads the slices of the written periods (`settleRecalculation`) — and survives unmounting of the panel.
   * The status row is `useRecalculationStatus` (keys `grid.recalculat…`, as in the grid), with no timer of its own.
   */
  const [recalculationJobId, setRecalculationJobId] = useState<string | null>(null);
  const recalc = useRecalculationStatus(recalculationJobId);

  const save = useMutation({
    mutationFn: ({ fields, version }: { readonly fields: readonly PatchHeaderField[]; readonly version: number | null }) =>
      patchDocumentHeader(documentId, fields, seed?.dto.version ?? header.data?.version ?? '', version),
    onSuccess: (result) => {
      queryClient.setQueryData(['document-header', documentId], result);
      adopt(result);
      if (periodKey !== undefined) void refreshAfterDataChange(queryClient, documentId, { kind: 'status', periodKey });
      for (const job of result.recalculationJobs ?? []) {
        if (job.jobId.length > 0) followRecalculation(queryClient, job.jobId, documentId, job.periodKey);
      }
      setRecalculationJobId(shownRecalculationJob(result.recalculationJobs, periodKey));
      showDone(t('document.header.saved'));
    },
    onError: async (error) => {
      // ⛔ Someone else changed the header (`409`): reread the CURRENT values — they become
      // the reference point (new `baseVersion`) — but do NOT erase what the person typed
      // (`D1-04`, AN-104). Fields the other edit did not touch stay with the
      // person's values; coinciding ones are shown as "yours / current" (`headerConflict`), and
      // "Save" is disabled until the person decides: silently overwriting someone else's
      // by re-saving with the new version is not allowed.
      if (error instanceof EcrApiError && error.problem.status === 409) {
        const fresh = await header.refetch();
        if (fresh.data === undefined) return;

        const merged = mergeAfterConflict(seedFields, fieldsOf(fresh.data), draft);
        setSeed({ documentId, dto: fresh.data, typedUnder });
        setDraft(merged.draft);
        setHeaderConflict(merged.conflicts);
        if (merged.gone.length > 0) {
          const values = merged.gone.map((field) => `${localized(field.label)}: ${conflictValueText(field, draft[field.code], readable)}`);
          showWarning(t('document.header.goneFields', { fields: values.join('; ') }), `header-gone-${String(documentId)}`);
        }
      }
    },
  });

  const dirtyPatch = dirty.map((field) => patchFieldOf(field, effectiveValueOf(field, draft[field.code])));

  // ⚠ Snapshot for `UnsavedGuard`: it reads the state at the moment of the call (navigation,
  // tab close), not the one at registration.
  // ⛔ F381: this saving goes by itself, so it says the version the person typed under; only the button says the one shown now.
  const saveAsync = (fields: readonly PatchHeaderField[]): Promise<DocumentHeaderDto> => save.mutateAsync({ fields, version: typedUnder });
  const latest = useRef({ dirtyPatch, saveAsync });
  useEffect(() => {
    latest.current = { dirtyPatch, saveAsync };
  });

  /*
   * ⛔ Audit U13: the header is a source of unsaved changes for `UnsavedGuard`
   * (`shared/ui/unsavedSources.ts`), like the grid (`autosave.ts`) and grants
   * (`GrantsPanel.tsx`). Before, navigating via the menu with a changed header lost
   * the edits silently. The source is registered EXACTLY while the draft is changed: after
   * saving, cancelling or unmounting the registration is removed.
   */
  const hasDirty = dirty.length > 0;
  useEffect(() => {
    if (!hasDirty) return undefined;

    const off = registerUnsavedSource(HeaderUnsavedSourceId, {
      hasUnsaved: () => true,
      unsavedCount: () => latest.current.dirtyPatch.length,
      flush: (timeoutMs) => flushHeaderDraft(latest.current, timeoutMs),
    });

    // ⚠ Tab close: the header has no autosave (unlike the
    // grid, `registerUnloadFlush`), so the only protection is the browser's
    // native prompt. An invalid draft cannot be saved by a keepalive request anyway.
    const onUnload = (event: BeforeUnloadEvent): void => {
      if (latest.current.dirtyPatch.length > 0) event.preventDefault();
    };
    window.addEventListener('beforeunload', onUnload);

    return () => {
      off();
      window.removeEventListener('beforeunload', onUnload);
    };
  }, [hasDirty]);

  // ✎ PS-P2 (D-PS-6): a closed entry is not in the list as of the date — its name
  // is fetched separately ("name (closed)") instead of the raw id. The value is both
  // saved and draft: the field selected in the header is shown the same way.
  const unlistedRequests = useMemo(
    () =>
      lookupRegistryCodes.flatMap(({ id, code }) => {
        const ids = unlistedIdsOf(
          seedFields
            .filter((field) => field.dataType === 'Lookup' && field.lookupRegistryDefId === id)
            .map((field) => draft[field.code]),
          lookupEntriesByRegistryId.get(id),
        );

        return ids.length === 0 ? [] : [{ registryId: id, code, ids }];
      }),
    [lookupRegistryCodes, seedFields, draft, lookupEntriesByRegistryId],
  );
  const unlistedLabelsByRegistryId = useUnlistedLookupLabels(unlistedRequests, accessDocumentId);

  // ✎ doc-head-a2 (mockup A″, flaw 2): how many required header fields are empty BY THE SAVED values — the same rule
  // the server applies on submission (`RequiredHeaderCheck`: `IsRequired`, value empty or whitespace → `ECR-HDR-0422`).
  // The document header shows "Fill N required fields" next to "Submit", and a click expands this section and focuses the first field.
  const savedMissing = seedFields.filter((field) => field.isRequired && isEmptyHeaderValue(field.value));
  const savedMissingRequired = savedMissing.length;
  const firstMissingCode = savedMissing[0]?.code ?? null;
  const revealRequired = useRef<() => void>(() => undefined);
  useEffect(() => {
    revealRequired.current = () => {
      setOpened(true);
      const panel = document.querySelector<HTMLElement>('[data-testid="document-header-panel"]');
      panel?.scrollIntoView?.({ block: 'nearest' });
      // The field appears after expansion (Collapse) — focus on the next frame.
      requestAnimationFrame(() => {
        // `CSS.escape` is not everywhere (jsdom) — the field code in the attribute quotes only needs escaping of quotes and backslashes.
        const code = firstMissingCode === null ? null : firstMissingCode.replace(/["\\]/g, '\\$&');
        const box = code === null ? null : panel?.querySelector<HTMLElement>(`[data-header-field-box="${code}"]`);
        box?.querySelector<HTMLElement>('input:not([type="hidden"]), textarea, button')?.focus();
      });
    };
  });
  const [stableReveal] = useState(() => () => revealRequired.current());
  // `stableReveal` is one per panel, so it is also the panel's name in `publish…`. ⛔ F387: what was said is taken back in a LAYOUT cleanup:
  // it runs before the panel that takes this one's place speaks; a passive one ran after it and erased the new word.
  useLayoutEffect(() => {
    publishRequiredHeader(savedMissingRequired > 0 ? { missing: savedMissingRequired, reveal: stableReveal } : null, stableReveal);
  }, [savedMissingRequired, stableReveal]);

  // Whether the "Document header" row is there: "Discussion · History" stand on it, or next to Issues when there is none.
  const { lost, notice } = keptRead(header);
  const headerRow = header.isPending ? 'pending' : lost === null && seedFields.length > 0 ? 'present' : 'absent';
  useLayoutEffect(() => {
    if (collapsible) publishHeaderRow(headerRow, stableReveal);
  }, [collapsible, headerRow, stableReveal]);
  useLayoutEffect(() => () => {
    publishRequiredHeader(null, stableReveal);
    publishHeaderRow(null, stableReveal);
  }, [stableReveal]);

  // ⚠ While the first request is in progress — nothing: the page already shows several
  // simultaneous loads (`summary`/`tables`/`validation`), and one more
  // skeleton here would add noise without information (the same choice as
  // `SheetFillSummary`).
  if (header.isPending) return null;

  if (lost !== null) return lost;

  // ⚠ Fields — from the draft reference point (`seed`), not from the latest response:
  // that is what "changed" is compared against, and what the person saw.
  const fields = seedFields;

  // ⛔ Mutation proof of the task: an empty field list — NO panel at all.
  if (fields.length === 0) return null;

  function setField(code: string, value: unknown): void {
    setDraft((current) => ({ ...current, [code]: value }));
  }

  function resetDraft(): void {
    // ⚠ Cancel — to the LATEST known server response, not to the old
    // reference point: other people's edits that arrived with a refetch become visible.
    if (header.data !== undefined) adopt(header.data);
    setHeaderConflict([]);

    // ⛔ N3-10: a save refusal kept the section expanded (`mustStayOpen`), but "Cancel" did not clear it -
    // the person could not collapse the header without saving anything.
    save.reset();
  }

  /*
   * ✎ UI-16: when the section can NOT be kept collapsed — the person must see
   * the field: a required one empty, an invalid date, an unsaved edit (do not
   * hide what is not yet saved), a save refusal.
   */
  // ⛔ N3-10: only what the person CAN fill in. Without edit permission (`canEdit=false`) and for Contract
  // service fields (File Number, Version - read-only) an empty required field would keep the section
  // expanded for a reason that cannot be removed.
  const missingRequired = fields.filter(
    (field) =>
      canEdit &&
      !isContractReadOnly(contractKeyOf(field)) &&
      field.isRequired &&
      isEmptyHeaderValue(draft[field.code]),
  );
  // ⛔ AN-96 (tail of N3-10): `409` left `save.error` FOREVER — and after "Take current" (the draft matched the
  // server, nothing changed, no conflicts) the red banner about a stale header hung there, and the section did not
  // collapse (`mustStayOpen`). The `409` refusal is exhausted when its cause is gone: no edits and the
  // "yours / current" decision already made. While there is something to decide or save, the banner stays.
  const staleSaveError =
    save.error instanceof EcrApiError &&
    save.error.problem.status === 409 &&
    dirty.length === 0 &&
    headerConflict.length === 0;
  const saveError = staleSaveError ? null : (save.error ?? null);
  const mustStayOpen =
    missingRequired.length > 0 ||
    invalidDates.size > 0 ||
    dirty.length > 0 ||
    headerConflict.length > 0 ||
    saveError !== null;
  const expanded = !collapsible || opened || mustStayOpen;
  const bodyId = `document-header-body-${String(documentId)}`;

  // A field value as the person reads it: the name of the registry entry and the unit code, not the identifier.
  const readable = (field: DocumentHeaderField, value: unknown): string | null =>
    headerSummaryValue(
      field,
      value,
      field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
        ? EmptyLookupEntries
        : (lookupEntriesByRegistryId.get(field.lookupRegistryDefId) ?? EmptyLookupEntries),
      units.data ?? null,
      field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
        ? undefined
        : unlistedLabelsByRegistryId.get(field.lookupRegistryDefId),
      lookupDenied(field),
      // ✎ AC-4 (submitted-months-view): while the registry loads, the summary does not show an id instead of a name ("Area 442").
      field.lookupRegistryDefId !== null &&
        field.lookupRegistryDefId !== undefined &&
        (registryAccess === 'pending' || (lookupPendingByRegistryId.get(field.lookupRegistryDefId) ?? registriesList.isPending)),
    );

  const summary = fields
    .map((field) => {
      const shown = readable(field, draft[field.code]);

      return shown === null ? null : `${localized(field.label)} ${shown}`;
    })
    .filter((part): part is string => part !== null)
    .slice(0, 3);

  const { contract: contractFields, other } = splitContractFields(fields);

  // File Number (BusinessKey) and Version (template version) are service fields, not HeaderFieldDef: values
  // come from the document, the row is inserted into its place by Excel order.
  const serviceValues: Partial<Record<ContractKey, string | undefined>> = {
    fileNumber: businessKey,
    version: templateVersion,
    template: templateCode,
  };
  const contract: readonly (readonly [ContractKey, DocumentHeaderField | null])[] =
    contractFields.length === 0
      ? []
      : [
          ...contractFields,
          ...(['fileNumber', 'template', 'version'] as const)
            .filter((key) => serviceValues[key] !== undefined && !contractFields.some(([k]) => k === key))
            .map((key) => [key, null] as const),
        ].sort((a, b) => contractRank(a[0]) - contractRank(b[0]));

  // jh1: the permit registry of a header permit field (a published permit type or a group), else `undefined`.
  const permitRegistryOf = (field: DocumentHeaderField): { code: string } | undefined =>
    field.dataType === 'Lookup' && field.lookupRegistryDefId !== null && field.lookupRegistryDefId !== undefined
      ? lookupRegistryCodes.find((registry) => registry.id === field.lookupRegistryDefId && registry.inProjectWindow)
      : undefined;

  const renderField = (field: DocumentHeaderField, key: ContractKey | null): JSX.Element => {
    // ✎ doc-head-a2: a wrapper without its own layout (`display: contents`) — "Fill N required fields" finds the field by code.
    const input = (
      <div key={field.code} style={FieldBoxStyle} data-header-field-box={field.code}>
        {renderInput(field, key)}
      </div>
    );
    const permitRegistry = periodKey === undefined ? undefined : permitRegistryOf(field);
    if (periodKey === undefined || permitRegistry === undefined) return input;

    const saved = Number(cellText(field.value));

    return (
      <Stack key={field.code} gap="xs" className="ecr-header-fields-wide">
        {input}
        <HeaderPermitSection
          documentId={documentId}
          periodKey={periodKey}
          fieldCode={field.code}
          registryCode={permitRegistry.code}
          currentEntryId={cellText(field.value).length > 0 && Number.isFinite(saved) ? saved : null}
          canEdit={canEdit && dirty.length === 0}
          templateVersionId={shownVersion}
        />
      </Stack>
    );
  };

  const renderInput = (field: DocumentHeaderField, key: ContractKey | null): JSX.Element => (
    <HeaderFieldInput
      key={field.code}
      field={field}
      labelText={key === null ? undefined : bilingualLabel(field)}
      value={key !== null && serviceValues[key] !== undefined ? serviceValues[key] : draft[field.code]}
      // Service fields — readOnly without disabled: focusable and readable from the keyboard.
      readOnly={isContractReadOnly(key) && field.dataType === 'String'}
      disabled={isContractReadOnly(key) ? field.dataType !== 'String' : !canEdit || save.isPending}
      onChange={(value) => setField(field.code, value)}
      onInvalidDate={(invalid) => markInvalidDate(field.code, invalid)}
      onBlur={() => markTouched(field.code)}
      error={
        field.isRequired &&
        !isContractReadOnly(key) &&
        isEmptyHeaderValue(draft[field.code]) &&
        (showRequiredErrors || touched.has(field.code))
          ? t('document.header.requiredError')
          : // Rule (h1): a refusal naming this field (e.g. the permit does not cover the months with data) — under it.
            (headerFieldRefusal(saveError, field.code) ?? undefined)
      }
      lookupEntries={
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? EmptyLookupEntries
          : (lookupEntriesByRegistryId.get(field.lookupRegistryDefId) ?? EmptyLookupEntries)
      }
      lookupPending={
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? false
          : registryAccess === 'pending' ||
            (lookupPendingByRegistryId.get(field.lookupRegistryDefId) ?? registriesList.isPending)
      }
      lookupDenied={lookupDenied(field)}
      units={units.data ?? null}
      unlistedLabels={
        field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined
          ? undefined
          : unlistedLabelsByRegistryId.get(field.lookupRegistryDefId)
      }
    />
  );

  const body = (
    <>

      {lookupError !== null && <ErrorAlert error={lookupError} onRetry={refetchLookups} />}
      {hasUnitFields && units.error !== null && (
        <ErrorAlert error={units.error} onRetry={() => void units.refetch()} />
      )}

      {contract.length > 0 && (
        <Stack gap="xs" data-testid="document-header-contract">
          <Title order={3} size="h5">{t('document.header.contract.title')}</Title>
          <div className="ecr-header-fields">
            {contract.map(([key, field]) =>
              field === null ? (
                <TextInput
                  key={key}
                  label={t(
                    key === 'version'
                      ? 'document.header.contract.version'
                      : key === 'template'
                        ? 'documents.template'
                        : 'document.header.contract.fileNumber',
                  )}
                  value={serviceValues[key] ?? ''}
                  readOnly
                  data-header-field={key}
                />
              ) : (
                renderField(field, key)
              ),
            )}
          </div>
        </Stack>
      )}

      {other.length > 0 && <div className="ecr-header-fields">{other.map((field) => renderField(field, null))}</div>}

      {headerConflict.length > 0 && (
        <Alert color="statusWarning" title={t('document.header.conflictTitle')} data-testid="document-header-conflict">
          <Text size="sm">{t('document.header.conflictHint')}</Text>
          <List size="sm" my="xs">
            {headerConflict.map((item) => {
              const field = fields.find((candidate) => candidate.code === item.code);
              const mine = field === undefined ? '' : conflictValueText(field, item.mine, readable);
              const theirs = field === undefined ? '' : conflictValueText(field, item.theirs, readable);

              return (
                <List.Item key={item.code} data-header-conflict={item.code}>
                  {sentenceWithValues(
                    ([yours, value]) =>
                      t('document.header.conflictItem', { field: field === undefined ? item.code : localized(field.label), yours, value }),
                    [
                      <ComparedValue key="yours" text={mine} against={theirs} />,
                      <ComparedValue key="theirs" text={theirs} against={mine} />,
                    ],
                  )}
                </List.Item>
              );
            })}
          </List>
          <Group gap="xs">
            <Button size="xs" onClick={() => setHeaderConflict([])} data-testid="document-header-conflict-keep">
              {t('document.header.conflictKeepMine')}
            </Button>
            <Button
              size="xs"
              variant="default"
              onClick={() => {
                setDraft((current) => {
                  const next = { ...current };
                  for (const item of headerConflict) next[item.code] = item.theirs;
                  return next;
                });
                setHeaderConflict([]);
              }}
              data-testid="document-header-conflict-current"
            >
              {t('document.header.conflictUseCurrent')}
            </Button>
          </Group>
        </Alert>
      )}

      {canEdit && (
        <Group gap="xs">
          <Button
            disabled={dirty.length === 0 || invalidDates.size > 0 || headerConflict.length > 0}
            loading={save.isPending}
            onClick={() => save.mutate({ fields: dirtyPatch, version: shownVersion })}
          >
            {t('common.save')}
          </Button>

          {dirty.length > 0 && (
            <Button variant="default" disabled={save.isPending} onClick={resetDraft}>
              {t('common.cancel')}
            </Button>
          )}

          {/* B35 W-2: the same recalculation status row as in the grid (`DocumentGrid`, `BE-05`). */}
          {recalc.outcome === 'running' && (
            <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="running">
              {t('grid.recalculating')}
            </Text>
          )}
          {/* F80: the header of the page waits for the methodologies after this edit too. */}
          {periodKey !== undefined && (
            <RecalculatedLine documentId={documentId} periodKey={periodKey} jobId={recalc.outcome === 'succeeded' ? recalculationJobId : null} formulasAt={recalc.finishedAt} />
          )}
          {periodKey === undefined && recalc.outcome === 'succeeded' && recalc.finishedAt !== null && (
            <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="succeeded">
              {t('grid.recalculated', { time: recalc.finishedAt })}
            </Text>
          )}
          {recalc.outcome === 'failed' && (
            <Badge color="statusWarning" variant="light" role="alert" data-recalc-status="failed">
              {t('grid.recalcFailed')}
            </Badge>
          )}
        </Group>
      )}

      {saveError !== null && <ErrorAlert error={saveError} />}
    </>
  );

  if (!collapsible) {
    return (
      <Stack gap="xs" data-testid="document-header-panel">
        <Title order={2} size="h4">{t('document.header.title')}</Title>
        {notice}
        {body}
      </Stack>
    );
  }

  const toggle = (
    <Title order={2} size="h4">
      <UnstyledButton
        aria-expanded={expanded}
        aria-controls={bodyId}
        aria-disabled={mustStayOpen || undefined}
        onClick={() => {
          if (!mustStayOpen) setOpened((value) => !value);
        }}
        data-testid="document-header-toggle"
        style={{ display: 'inline-flex', alignItems: 'baseline', gap: 'var(--mantine-spacing-xs)', maxWidth: '100%' }}
      >
        <span aria-hidden="true" style={{ display: 'inline-block', width: '1em' }}>
          {expanded ? '▾' : '▸'}
        </span>
        <span>{t('document.header.title')}</span>
        {!expanded && summary.length > 0 && (
          <Text component="span" size="sm" c="dimmed" fw={400} truncate="end" data-testid="document-header-summary">
            {`· ${summary.join(' · ')}`}
          </Text>
        )}
      </UnstyledButton>
    </Title>
  );

  return (
    <Stack gap="xs" data-testid="document-header-panel" data-expanded={expanded}>
      {/* ⚠ A button inside the heading ("accordion" pattern): the screen reader hears the heading
          level and the "collapsed/expanded" state. During `mustStayOpen`
          the button does not collapse — `aria-disabled` and an explanation in the summary. */}
      {toggleSlot === null ? toggle : createPortal(toggle, toggleSlot)}
      {notice}

      <Collapse in={expanded} id={bodyId}>
        <Stack gap="xs">{body}</Stack>
      </Collapse>
    </Stack>
  );
}

const contractRank = (key: ContractKey): number => ContractOrder.findIndex((entry) => entry.key === key);

/** /** Empty header field value: `null`, empty text. */
function isEmptyHeaderValue(value: unknown): boolean {
  return value === null || value === undefined || (typeof value === 'string' && value.trim().length === 0);
}

/**
 * Field value for the collapsed header summary (UI-16): the human name of the registry
 * entry and the unit code, not the identifier; `null` — nothing to show
 * (empty, a flag without a label).
 */
function headerSummaryValue(
  field: DocumentHeaderField,
  value: unknown,
  lookupEntries: readonly RegistryEntryDto[],
  units: readonly UnitRef[] | null,
  unlisted?: ReadonlyMap<number, string>,
  lookupDenied = false,
  lookupPending = false,
): string | null {
  if (isEmptyHeaderValue(value) || field.dataType === 'Bool') return null;

  if (field.dataType === 'Lookup' && lookupDenied) return t('document.header.lookupNoAccess');
  if (field.dataType === 'Lookup' && lookupPending) return t('document.header.lookupLoading');

  const id = typeof value === 'string' ? Number(value) : NaN;

  if (field.dataType === 'Lookup' && field.lookupRegistryDefId !== null && field.lookupRegistryDefId !== undefined) {
    return Number.isFinite(id) ? lookupCellDisplay(id, lookupEntries, unlisted) : null;
  }

  if (field.dataType === 'Unit') return Number.isFinite(id) ? unitCellDisplay(id, units) : null;

  return typeof value === 'string' || typeof value === 'number' ? String(value) : null;
}

/** /** One panel row: the field label and the input component by `dataType`. */
function HeaderFieldInput({
  field,
  labelText,
  readOnly,
  value,
  disabled,
  onChange,
  onInvalidDate,
  onBlur,
  error,
  lookupEntries,
  lookupPending,
  lookupDenied = false,
  units,
  unlistedLabels,
}: {
  field: DocumentHeaderField;
  /** The "EN — RU" label of the Contract section; without it — the localized field label. */
  labelText?: string | undefined;
  /** Contract section service field: visible and focusable, but not editable. */
  readOnly?: boolean | undefined;
  value: unknown;
  disabled: boolean;
  onChange: (value: unknown) => void;
  /** A1-02: text that is not a date was typed into the date field (`true`), or it was fixed (`false`). */
  onInvalidDate: (invalid: boolean) => void;
  /** ✎ RC16-Z35: the field lost focus. */
  onBlur?: (() => void) | undefined;
  /** ✎ RC16-Z35: error text under the field (`aria-invalid` + `aria-describedby` are set by Mantine). */
  error?: string | undefined;
  /** The field's registry entries (only for `dataType === 'Lookup'` with a set `lookupRegistryDefId`). */
  lookupEntries: readonly RegistryEntryDto[];
  /** Whether THIS field's registry is still loading (a separate request per registry). */
  lookupPending: boolean;
  /** Without `Registry.View` the entry names are unavailable: the value is neutral text, without id and without requests. */
  lookupDenied?: boolean;
  /** The list of units for `Unit` fields; `null` — has not arrived yet. */
  units: readonly UnitRef[] | null;
  /** PS-P2: labels of the field registry's closed entries ("name (closed)") — only for displaying the selected one. */
  unlistedLabels?: ReadonlyMap<number, string> | undefined;
}): JSX.Element {
  const label = `${labelText ?? localized(field.label)}${field.isRequired ? ' *' : ''}`;

  if (field.dataType === 'Bool') {
    return (
      <Checkbox
        label={label}
        disabled={disabled}
        checked={value === true}
        indeterminate={value !== true && value !== false}
        onChange={(event) => onChange(event.currentTarget.checked)}
        data-header-field={field.code}
      />
    );
  }

  if (field.dataType === 'Date') {
    return (
      <Suspense fallback={null}>
        <DateInput
          label={label}
          clearable
          disabled={disabled}
          value={typeof value === 'string' ? parseDateOnly(value) : null}
          onChange={(next) => onChange(formatDateOnly(next))}
          onInvalidChange={onInvalidDate}
          // ⛔ No `onBlur`: a parent rerender on blur resets the typed unparsed text (A1-02);
          // an empty required date is highlighted after Validate.
          error={error}
          data-header-field={field.code}
        />
      </Suspense>
    );
  }

  if (field.dataType === 'Unit') {
    // ⛔ `R-01`: a unit is a choice from a list by code, not a number as text.
    // The draft is an identifier string, as in `Lookup`; it is made a number by
    // `coerce(raw, 'Unit')` on save (`edits.ts`).
    const selectedId = typeof value === 'string' && value.trim().length > 0 ? Number(value) : null;
    const selectedIdValid = selectedId !== null && Number.isFinite(selectedId);
    const known = selectedIdValid && (units ?? []).some((unit) => unit.id === selectedId);
    const options = [
      ...unitChoices(units ?? []),
      // ⚠ A unit that is not in the list stays visible — the data exists.
      ...(selectedIdValid && !known
        ? [{ value: String(selectedId), label: unitCellDisplay(selectedId, units) }]
        : []),
    ];

    return (
      <Select
        label={label}
        disabled={disabled || units === null}
        searchable
        clearable
        nothingFoundMessage={units === null ? t('grid.listLoading') : t('grid.listNothingFound')}
        filter={findUnit}
        data={options}
        value={selectedIdValid ? String(selectedId) : null}
        onChange={(next) => onChange(next ?? '')}
        onBlur={onBlur}
        error={error}
        data-header-field={field.code}
      />
    );
  }

  if (field.dataType === 'Lookup') {
    // ⛔ Defensive fallback: the contract (`4f167396`) fills
    // `lookupRegistryDefId` for EVERY `Lookup` field, but the DTO leaves it
    // `null`-optional — a field without a registry degrades to the old behaviour
    // (raw number as text), instead of crashing or hiding data.
    if (field.lookupRegistryDefId === null || field.lookupRegistryDefId === undefined) {
      return (
        <TextInput
          label={label}
          description={t('document.header.lookupHint')}
          disabled={disabled}
          value={typeof value === 'string' ? value : ''}
          onChange={(event) => onChange(event.currentTarget.value)}
          data-header-field={field.code}
        />
      );
    }

    if (lookupDenied) {
      // readOnly without disabled: focusable and readable from the keyboard.
      return (
        <TextInput
          label={label}
          readOnly
          value={isEmptyHeaderValue(value) ? '' : t('document.header.lookupNoAccess')}
          data-header-field={field.code}
        />
      );
    }

    // ⚠ A Lookup field draft is the same STRING as for Int/Decimal (`Draft`,
    // comment at the top of the file): `effectiveValueOf` already coerces it to a number
    // via `coerce(raw, 'Lookup')` on save (`edits.ts`, the same
    // sink that `LookupCellEditor` sends to `PatchCells`). All that is left here
    // is converting string ⇄ `Select` choice.
    const selectedId = typeof value === 'string' && value.trim().length > 0 ? Number(value) : null;
    const selectedIdValid = selectedId !== null && Number.isFinite(selectedId);

    // ⛔ The same resolution as `LookupCellEditor.ts` for a grid cell: an entry
    // that is not among the loaded `entries` (deleted from the registry,
    // stale cache) — fallback to the raw identifier AS TEXT
    // (`lookupCellDisplay`, the same fallback, repeated here), not an empty value
    // and not a crash. PS-P2: such an option is `disabled` — shown as selected but
    // unavailable for a new choice. Mantine `Select` shows a label only for a value that IS
    // in `data` — so such an entry is added as a synthetic option.
    const known = selectedIdValid && lookupEntries.some((entry) => entry.id === selectedId);
    const entryLabels = entryLabelsOf(lookupEntries);
    const options = [
      ...lookupEntries.map((entry) => ({ value: String(entry.id), label: entryLabels.get(entry.id) ?? entry.display })),
      ...(selectedIdValid && !known
        ? [{ value: String(selectedId), label: lookupCellDisplay(selectedId, lookupEntries, unlistedLabels), disabled: true }]
        : []),
    ];

    return (
      <Select
        label={label}
        disabled={disabled || lookupPending}
        searchable
        // ⛔ C1-04: the registry is up to 50k entries (`LookupEntriesStaleTimeMs`), and a `Select` without a limit draws ALL
        // items into the DOM on open. The filter trims only what is shown: search goes over the whole list
        // (the same technique as the belt in `CreateProjectModal`).
        filter={LookupOptionsFilter}
        // ⛔ A required field is cleared neither by the cross nor by re-clicking the selected one; an optional one — by both.
        clearable={!field.isRequired}
        // ⛔ Re-click/Enter on the selected value does not clear it (neither required nor optional): clearing is only via the cross.
        allowDeselect={false}
        nothingFoundMessage={
          lookupPending ? t('document.header.lookupLoading') : t('document.header.lookupEmpty')
        }
        data={options}
        value={selectedIdValid ? String(selectedId) : null}
        // ⛔ An empty choice (X in `clearable`) means "remove the choice", not
        // "nothing happened": `onChange('')` is indeed called (the same
        // argument as in `LookupCellEditor.render`: `save(null)` on the empty
        // option), otherwise clearing an already selected field would be impossible.
        onChange={(next) => onChange(next ?? '')}
        onBlur={onBlur}
        error={error}
        // ✎ RC16-Z35: a long item (Location) is not silently truncated: wrapped in the list, in the field —
        // full text in the tooltip.
        title={options.find((option) => option.value === String(selectedId))?.label}
        renderOption={({ option }) => (
          <span title={option.label} style={{ whiteSpace: 'normal', overflowWrap: 'anywhere' }}>
            {option.label}
          </span>
        )}
        data-header-field={field.code}
      />
    );
  }

  return (
    <TextInput
      label={label}
      disabled={disabled}
      readOnly={readOnly}
      value={typeof value === 'string' ? value : ''}
      onChange={(event) => onChange(event.currentTarget.value)}
      onBlur={onBlur}
      error={error}
      data-header-field={field.code}
    />
  );
}
