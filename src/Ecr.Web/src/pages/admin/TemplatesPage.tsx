import { useMemo, useState, type JSX } from 'react';
import { Anchor, Button, Group, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { templatesListQuery } from '@/features/templates/templateQueries';
import type {
  CreateTemplateRequest,
  TemplateIdResponse,
  TemplateVersionsForTemplate,
  TemplateVersionSummary,
} from '@/api/types';
import {
  documentCount,
  draftCount,
  filterTemplateRows,
  publishedCount,
  toTemplateListRow,
  type TemplateListRow,
} from '@/features/templates/templateListModel';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { joinedError } from '@/shared/ui/failedRead';
import { FilterBar } from '@/shared/ui/FilterBar';
import { DialogFooter, fieldProblem, FormModal } from '@/shared/ui/FormModal';
import { ListPage } from '@/shared/ui/ListPage';
import { LocalizedInput, hasAnyText, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import type { StatItem, StatStripItems } from '@/shared/ui/StatStrip';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TruncatedListNote } from '@/shared/ui/TruncatedListNote';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { versionLabel } from '@/features/templates/versionLabel';
import { useTemplateImport } from '@/features/templates/TemplateImportLauncher';

/**
 * Template list (`UI-34`): current version, draft, state.
 *
 * Mockup: `docs/design/hybrid/screens-templates.js` → "1. /admin/templates —
 * list" (`ListPage + StatStrip`, `KIT.md` §1.5 and §3): header with an explanation and
 * one main action, a metrics strip, one filter row, a table; a click
 * on a row leads to the template card.
 *
 * ⚠ The chain of badges of ALL versions and the "New version" button in the row are removed per the
 * mockup: version history and clone live on the template card
 * (`TemplateVersionsSection`, `NewTemplateVersionModal`), while the list answers
 * "what is in force now and what is in progress". The presentation revision (`PresentationRevision`,
 * D-16) stays next to the current version — without it it is unclear why the cache
 * updated without a new version.
 */
export function TemplatesPage(): JSX.Element {
  const queryClient = useQueryClient();
  const session = useSession();

  const [creating, setCreating] = useState(false);
  const [code, setCode] = useState('');
  const [name, setName] = useState<LocalizedValue>({});
  const [codeError, setCodeError] = useState<string | null>(null);

  // ⛔ PSS-19c: all templates, not the first 100 silently (`templatesListQuery` — shared description of the key and the read).
  const templates = useQuery(templatesListQuery);

  const items = templates.data?.items ?? [];
  const templateIds = items.map((template) => template.id);

  /*
   * ⛔ BR-07: before this there stood `useQueries` — a SEPARATE HTTP versions request for
   * EACH template in the list (N templates → N requests; a performance gap confirmed on 2026-09-25).
   * Versions were read PER TEMPLATE:
   * `GET /api/v1/templates/{id}/versions` (before the audit the page hit
   * `/api/v1/template-versions`, which does not exist — `A7-03`).
   *
   * Now — ONE request for the whole visible list:
   * `GET /api/v1/templates/versions?ids=...` (`TemplatesController.
   * ListVersionsForTemplates` → `ListTemplateVersionsHandler.HandleBatchAsync`).
   *
   * ⚠ The cache key is `queryKeys.templates.versionsBatch(ids)`: deliberately NOT
   * a prefix nor a suffix of `versionsOf(id)`/`allVersionsOf()` — those stay
   * a SEPARATE entry, because OTHER screens still rely on them
   * (`TemplateVersionsSection`, `ExpressionsPage`, `TemplateVersionPage`,
   * `CreateProjectModal`, `breadcrumbResolvers`).
   */
  const versionsBatch = useQuery({
    queryKey: queryKeys.templates.versionsBatch(templateIds),
    queryFn: () => {
      const idsQuery = templateIds.map((id) => `ids=${id}`).join('&');
      return apiFetch<readonly TemplateVersionsForTemplate[]>(
        `/api/v1/templates/versions?${idsQuery}`,
      );
    },
    enabled: templateIds.length > 0,
  });


  /**
   * Template creation (`FR-2.1`).
   *
   * ⛔ The action was not in the interface at all: the guard considered `POST /templates`
   * reachable only because the client reads `GET /templates` at the same address
   * (`A7-42`). That is, the system's first template could not be created other than by
   * a request bypassing the interface.
   */
  const create = useMutation({
    mutationFn: () =>
      apiFetch<TemplateIdResponse>('/api/v1/templates', {
        method: 'POST',
        body: JSON.stringify({ code: code.trim(), nameL10n: name } satisfies CreateTemplateRequest),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.list() });
      setCreating(false);
      setCode('');
      setName({});
      showDone(t('templates.created'));
    },
    // ✎ AC-2 (tester 06.12, "toast covers the caption"): a refusal about the entered value (code taken, invalid) — under the code field.
    onError: (error) => {
      const problem = fieldProblem(error);
      if (problem === null) showApiError(error);
      else setCodeError(problem.message);
    },
  });

  const editable = can(session.data, 'Template.Edit');
  // Template package import (`Template.Import`): a secondary header action; the dialog — a lazy chunk.
  const templateImport = useTemplateImport();

  const navigate = useNavigate();
  const [params] = useSearchParams();
  const [stat, setStat] = useUrlState('stat');
  const setParams = useUrlParamsSetter();

  /*
   * Versions of a ROW — by template identifier, not by row position.
   *
   * ⛔ Until then there stood `versionQueries[index]`, where `index` is the position in
   * `page.items.map(...)`. While the row order matched the server response
   * order, the formula worked; the `DataTable` header REORDERS this order, and the same
   * formula would give a row SOMEONE ELSE'S version list — the link would lead to a
   * version of another template, while remaining entirely plausible-looking.
   *
   * ⚠ Now the source is a Map by `templateId` from ONE batch response, not
   * a position in an array of parallel requests: the same rule, a new carrier.
   */
  /*
   * ⚠ Rows are built only when BOTH templates AND versions have arrived: a row without versions
   * would show "Not published yet" where versions are simply still loading.
   * `undefined` is "not known yet" for `DataTable` (skeleton), not "empty".
   */
  const rows = useMemo<readonly TemplateListRow[] | undefined>(() => {
    if (templates.data === undefined) return undefined;
    if (templates.data.items.length > 0 && versionsBatch.data === undefined) return undefined;

    const versionsOf = new Map<number, readonly TemplateVersionSummary[]>(
      (versionsBatch.data ?? []).map((entry) => [entry.templateId, entry.versions]),
    );

    return templates.data.items.map((template) =>
      toTemplateListRow(template, versionsOf.get(template.id) ?? []),
    );
  }, [templates.data, versionsBatch.data]);

  const query = params.get('q');
  const state = params.get('state');
  const filtered = query !== null || state !== null || stat !== null;

  const visible = useMemo(
    () => (rows === undefined ? undefined : filterTemplateRows(rows, { query, state, stat })),
    [rows, query, state, stat],
  );

  const versionLink = (templateId: number, version: TemplateVersionSummary): JSX.Element => (
    <Anchor
      component={Link}
      size="sm"
      ff="monospace"
      to={`/admin/templates/${String(templateId)}/versions/${String(version.id)}`}
      // ⛔ The version link lives in a row that itself leads to the template card:
      // without this a click on the version would open the version and the card right there too.
      onClick={(event) => event.stopPropagation()}
    >
      {versionLabel(version)}
    </Anchor>
  );

  /*
   * ⚠ Six mockup columns: Template · Current version · Draft · Documents ·
   * Updated · State. What the server does not return (the moment the draft was edited) is absent from the
   * cells (`D15-06`): under the draft — who and when CREATED it.
   */
  /*
   * ⚠ The fields of the new contract (`TemplateListSummary`) are optional: before it
   * the server does not return them, and then the "Documents"/"Updated" columns and the metric
   * "documents using them" are not drawn at all (`D15-06`), rather than shown as zeros.
   */
  const hasDocuments = rows?.some((row) => row.template.documentCount !== undefined) ?? false;
  const hasUpdated = rows?.some((row) => row.template.updatedAt !== undefined) ?? false;

  const allColumns: readonly (DataTableColumn<TemplateListRow> | null)[] = [
    {
      key: 'code',
      label: t('templates.card'),
      minWidth: 200,

      /*
       * ⛔ `UI-09`: the code is a LINK to the template card; without it there was no
       * entry to the template itself from the list. Two lines, as in the mockup: name-link and
       * the code under it; without a name the code itself becomes the link.
       *
       * ⚠ `sortValue` explicitly: `render` gives a node, and sorting must be by what
       * the person sees as the first line.
       */
      render: (row) => {
        const link = (
          <Anchor
            component={Link}
            size="sm"
            to={`/admin/templates/${String(row.template.id)}`}
            onClick={(event) => event.stopPropagation()}
          >
            {row.name.length > 0 ? row.name : row.template.code}
          </Anchor>
        );

        return row.name.length > 0 ? (
          <TwoLine primary={link} secondary={row.template.code} mono />
        ) : (
          link
        );
      },
      sortValue: (row) => (row.name.length > 0 ? row.name : row.template.code),
    },
    {
      key: 'current',
      label: t('templates.currentVersion'),
      sortValue: (row) => row.current?.version ?? '',
      render: (row) => {
        if (row.current !== null) {
          return (
            <Group gap="xs" wrap="nowrap">
              {versionLink(row.template.id, row.current)}
              {/* ✎ AC-14: "Appearance revision N" — a technical counter; it is not in the list (it stays in the version details). */}
            </Group>
          );
        }

        if (row.lastDeprecated !== null) {
          return (
            <TwoLine
              primary={versionLink(row.template.id, row.lastDeprecated)}
              secondary={t('templates.noCurrentVersion')}
            />
          );
        }

        return (
          <Text size="sm" c="dimmed">
            {t('templates.notPublished')}
          </Text>
        );
      },
    },
    {
      key: 'draft',
      label: t('templates.draft'),
      sortValue: (row) => row.draft?.version ?? '',
      render: (row) => {
        if (row.draft === null) return null;

        const author = row.template.draftAuthorDisplayName ?? null;

        return author === null ? (
          versionLink(row.template.id, row.draft)
        ) : (
          <TwoLine
            primary={versionLink(row.template.id, row.draft)}
            secondary={t('templates.draftBy', { name: author })}
          />
        );
      },
    },
    !hasDocuments ? null : {
      key: 'documents',
      label: t('templates.documents'),
      num: true,
      title: t('templates.documentsHint'),
      sortValue: (row) => row.template.documentCount ?? 0,
      render: (row) => row.template.documentCount ?? null,
    },
    !hasUpdated ? null : {
      key: 'updated',
      label: t('templates.updated'),
      sortValue: (row) => row.template.updatedAt ?? '',
      render: (row) => <Timestamp value={row.template.updatedAt} dateOnly />,
    },
    {
      key: 'state',
      label: t('templates.state'),
      sortValue: (row) => row.state ?? '',
      render: (row) =>
        row.state === null ? null : row.state === 'Archived' ? (
          // ⚠ Archive is a TEMPLATE state, not a version one: the `project` dictionary has the same
          // `Archived` (muted), while `version` does not have it.
          <StatusBadge kind="project" state="Archived" quiet />
        ) : (
          <StatusBadge kind="version" state={row.state} quiet />
        ),
    },
  ];
  const columns = allColumns.filter(
    (column): column is DataTableColumn<TemplateListRow> => column !== null,
  );

  const documents = rows === undefined ? null : documentCount(rows);

  /*
   * ⚠ The strip is only from complete data: a metric "0 drafts" computed before versions
   * arrive would be untrue, not zero (`StatStrip`: zero is data).
   * "documents using them" — only documents of projects visible to the reader
   * (`TemplateSummary.documentCount`).
   */
  const stats =
    rows === undefined || rows.length === 0
      ? undefined
      : {
          label: t('templates.stats'),
          items: withDocuments(documents, [
            { id: 'all', label: t('templates.stat.all'), value: rows.length, filter: false },
            {
              id: 'published',
              label: t('templates.stat.published'),
              value: publishedCount(rows),
              hint: t('templates.stat.publishedHint'),
            },
            {
              id: 'drafts',
              label: t('templates.stat.drafts'),
              value: draftCount(rows),
              hint: t('templates.stat.draftsHint'),
            },
          ] as const),
          active: stat,
          onSelect: setStat,
        };

  return (
    <>
      <ListPage
        header={{
          title: t('templates.title'),
          count: rows?.length,
          // Page explanation INSTEAD of the route explanation; `<p>` inside `<p>` also disappeared (batch-2-a, defect 3).
          description: t('templates.subtitle'),
          primary: editable
            ? { label: t('templates.create'), onClick: () => setCreating(true) }
            : undefined,
          secondary: templateImport.allowed
            ? [{ label: t('templatePackage.importAction'), onClick: templateImport.open }]
            : undefined,
        }}
        stats={stats}
        filters={
          rows === undefined || rows.length === 0 ? null : (
            <FilterBar
              search={{
                label: t('templates.search'),
                placeholder: t('templates.searchPlaceholder'),
              }}
              filters={[
                {
                  id: 'state',
                  label: t('templates.state'),
                  placeholder: t('templates.stateAll'),
                  // ⚠ Keys as literals: the `EndpointCoverageTests` guard must
                  // see which catalog strings reach the screen.
                  options: [
                    { value: 'Published', label: t('status.version.Published') },
                    { value: 'Draft', label: t('status.version.Draft') },
                    { value: 'Deprecated', label: t('status.version.Deprecated') },
                    { value: 'Archived', label: t('status.project.Archived') },
                  ],
                },
              ]}
              clearLabel={t('filters.clear')}
            />
          )
        }
        table={
          /*
           * ⛔ The versions error is deliberately mixed into the list error: otherwise
           * templates would be shown without current versions — i.e. "not
           * published" instead of "versions failed to load" (FR-14.22).
           *
           * ⚠ `rows` is `undefined` until data arrives: `?? []` would turn
           * "not asked yet" into "empty" (`DataTable` holds the states itself).
           */
          <>
          <DataTable<TemplateListRow>
            columns={columns}
            rows={visible}
            rowKey={(row) => String(row.template.id)}
            urlSortParam="sort"
            isPending={templates.isPending || (rows === undefined && versionsBatch.isPending)}
            error={joinedError(templates, versionsBatch)}
            emptyTitle={t('templates.empty')}
            emptyHint={t('templates.emptyHint')}
            filtered={filtered}
            noMatchTitle={t('templates.noMatch')}
            onClearFilters={() => setParams({ q: null, state: null, stat: null })}
            clearFiltersLabel={t('filters.clear')}
            onRowClick={(row) => navigate(`/admin/templates/${String(row.template.id)}`)}
            onRetry={() => {
              void templates.refetch();
              void versionsBatch.refetch();
            }}
          />
          {/* PSS-19c / L4: the list was read only up to the safety limit — stated outright. */}
          <TruncatedListNote list={templates.data} />
          </>
        }
      />

      <FormModal opened={creating} onClose={() => setCreating(false)} title={t('templates.create')}>
        {/* ⚠ The code is the template's business key: projects reference
            the template by it, and it cannot be changed afterwards. */}
        <TextInput
          label={t('templates.code')}
          description={t('templates.codeHint')}
          value={code}
          error={codeError}
          onChange={(event) => {
            setCode(event.currentTarget.value);
            setCodeError(null);
          }}
          data-autofocus
        />

        <LocalizedInput
          label={t('templates.name')}
          description={t('templates.nameHint')}
          value={name}
          onChange={setName}
        />

        <DialogFooter mt="md">
          <Button variant="default" onClick={() => setCreating(false)}>
            {t('common.cancel')}
          </Button>
          <Button
            data-dialog-primary
            disabled={code.trim().length === 0 || !hasAnyText(name)}
            loading={create.isPending}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the dialog is always mounted, "Cancel" does not reset the form — the button of the closed `Modal`
              // (~200 ms in the DOM) created a template even after the cancel.
              if (!creating || create.isPending) return;
              create.mutate();
            }}
          >
            {t('common.save')}
          </Button>
        </DialogFooter>
      </FormModal>

      {templateImport.dialog}
    </>
  );
}

/**
 * The fourth strip metric — only when the server returns the documents counter.
 *
 * ⚠ A separate function, not a conditional array element: `StatStripItems` is a union
 * of tuples (`L4` in the type), and an array with `null` does not fit it.
 */
function withDocuments(
  documents: number | null,
  base: readonly [StatItem, StatItem, StatItem],
): StatStripItems {
  if (documents === null) return base;

  return [
    ...base,
    {
      id: 'documents',
      label: t('templates.stat.documents'),
      value: documents,
      hint: t('templates.stat.documentsHint'),
    },
  ];
}
