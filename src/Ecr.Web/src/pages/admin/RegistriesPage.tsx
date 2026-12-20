import { useMemo, useRef, useState, type JSX } from 'react';
import { Badge, Button, Group, Select, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, RegistryEntryDto } from '@/api/types';
import { useDeleteRegistryEntry } from '@/features/registries/api';
import { isExternalRegistry } from '@/features/registries/externalRegistry';
import {
  LazyCreateRegistryModal,
  LazyDeleteEntryDialog,
  LazyRegistryEntryEditor,
  LazyValidityEditor,
} from '@/features/registries/lazyDialogs';
import { RegistryImportPanel, type RegistryImportHandle } from '@/features/registries/RegistryImportPanel';
import { RegistriesList } from '@/features/registries/list/RegistriesList';
import { RegistryExportButton } from '@/features/registries/export/RegistryExportButton';
import { EntryUsageButton } from '@/features/registries/rc814/EntryUsageButton';
import { SourceKindSwitch } from '@/features/registries/SourceKindSwitch';
import { ArchivedRegistriesList } from '@/features/registries/deletion/ArchivedRegistriesList';
import { todayDateOnly } from '@/shared/format';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { FilterBar, FilterRow } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';

/**
 * What stands at the edge of an entry's validity window when there is NO edge.
 *
 * ⛔ Not a dash - and this is not a new decision, but the same one already accepted for the action window
 * of a methodology constant (`MethodologyConstantsPanel`, `#415`). The default
 * `Timestamp` is a dash, and it reads as "no value"; an entry with an empty
 * `validTo` does not "have no end date" - it is **valid onward**, and this is exactly what
 * distinguishes it from an entry withdrawn from circulation by a date (`FV-8.5`). A dash here
 * would lie in the costliest direction: a person is looking for why a document row
 * became orphaned (`FV-8.13`), and the cell says "empty here".
 *
 * ⚠ The symbol itself is not new here: the string concatenation that this set replaces already
 * printed `'…'` - i.e. the MEANING was right from the start, only the
 * set was missing. Two pages must answer the same question the same way,
 * otherwise "…" on one and a dash on the other read as different data states.
 *
 * ⚠ A symbol, not a word from the catalog, on purpose: a label ("open-ended") is a new
 * `ui-strings` key in three languages and a seed row, i.e. other people's files. An ellipsis
 * is language-neutral and reads from both sides of the window.
 */
const Unbounded = '…';

/**
 * `/admin/registries`: without `?code=` - the list of registries with a drawer (`UI-35`,
 * `features/registries/list`); with `?code=` - the single registry page below.
 *
 * ⚠ The branching is HERE, not inside the registry page: the two views have different
 * queries and states, and a conditional early `return` in the middle of hooks would break their order.
 */
export function RegistriesPage(): JSX.Element {
  const [code] = useUrlState('code');

  return code === null ? <RegistriesList /> : <RegistryOverview />;
}

/**
 * Registry builder: schema, data, temporality.
 *
 * ⚠ The validity window is always shown, even when empty. An entry without a window and
 * an entry valid until last month look the same in the list - and it is
 * the latter that orphans document rows (FV-8.13).
 */
function RegistryOverview(): JSX.Element {
  const [code, setCode] = useUrlState('code');
  const session = useSession();

  /*
   * ⛔ UI-audit-pass 8, lane4, item 6: the registry entries table was a bare
   * list without any search or filter - the accessibility tree also
   * confirmed the absence of the control. A client-side filter is sufficient: this
   * query (`entries` below) returns the FULL array without cursor/pagination -
   * the server does not split the response into pages here (`RegistryEntryDto[]`, not
   * `Paged*`), so filtering what is already loaded is cheaper and faster than
   * adding a search parameter to the API for a list that is whole anyway.
   *
   * ⚠ The value moved from `useState` to the URL (`?q=`) together with the move to
   * `FilterBar` - this is a requirement of the set itself (`FV-14.29`), not a preference:
   * the filter row otherwise cannot work, because each of its fields reads `useUrlState`
   * EXACTLY. The same parameter is read here, not via the filter row's `onChange`:
   * the page needs the value in THE SAME render as the table, and
   * `onChange` is called from an effect - i.e. one tick later.
   */
  const [query, setQuery] = useUrlState('q');

  // `undefined` - dialog closed; `null` - new entry; object - edit.
  const [editing, setEditing] = useState<RegistryEntryDto | null | undefined>(undefined);

  // The entry whose validity window is being edited.
  const [validity, setValidity] = useState<RegistryEntryDto | null>(null);

  // The entry being confirmed before deletion (`FV-8.6`).
  const [deleting, setDeleting] = useState<RegistryEntryDto | null>(null);

  // Creating a registry from scratch (directive #11, T4): until then the system had
  // no way available to a person to add a registry that is not in the seed.
  const [creating, setCreating] = useState(false);

  // Dialogs for the "More" menu items and secondary header actions: they have no buttons of their own (REG-UI 3/3).
  const [exporting, setExporting] = useState(false);
  const [switching, setSwitching] = useState(false);
  const importRef = useRef<RegistryImportHandle>(null);

  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
  });

  const selected = registries.data?.find((registry) => registry.code === code);

  /*
   * ⛔ Live-run defect: `GET …/entries` required `asOf` UNCONDITIONALLY for
   * ANY registry (the server was fixed in `GetRegistryEntriesHandler.cs`,
   * the same PR). A non-temporal registry (`isTemporal === false`) has no
   * date on which the listing depends - and `asOf` for it is now
   * not sent at all, rather than filled with "today" for show.
   * For a temporal one - today's date of the CLIENT: this screen shows the "current"
   * state of the registry to an administrator, without the document period context (which exists
   * only in `DocumentGrid`/`DocumentHeaderPanel`).
   */
  // `asOf` of a temporal registry on this screen - the client's today (a listing without period context).
  const asOf = selected?.isTemporal === true ? todayDateOnly() : null;

  const entries = useQuery({
    queryKey: [...queryKeys.registries.entries(code ?? ''), asOf],
    queryFn: () => {
      // ⚠ The base path is a SEPARATE template string, without `?asOf=` inside:
      // `EndpointCoverageTests.Every_address_the_client_calls_exists_on_the_server`
      // reads the source with a regex that takes ALL content BETWEEN a pair of quotes as
      // the address - a query string in the same literal would look to it like
      // a separate (and non-existent) server route.
      const baseUrl = `/api/v1/registries/${encodeURIComponent(code ?? '')}/entries`;

      return apiFetch<RegistryEntryDto[]>(
        asOf === null ? baseUrl : `${baseUrl}?asOf=${asOf}`,
      );
    },
    enabled: code !== null && selected !== undefined,
  });

  const remove = useDeleteRegistryEntry(code ?? '');

  const needle = (query ?? '').trim().toLowerCase();

  /*
   * ⛔ `undefined` must stay `undefined`: `?? []` would turn "the request
   * was not made yet" (no registry selected) into "no entries" - exactly the substitution
   * that `AsyncBoundary` inside the table catches.
   *
   * ⚠ Filtering moved HERE from the `AsyncBoundary` body: the set's table must
   * receive the already narrowed list TOGETHER with the `filtered` flag, otherwise it
   * cannot tell "nothing found" from "nothing exists".
   */
  const rows = useMemo<readonly RegistryEntryDto[] | undefined>(() => {
    const all = code === null ? undefined : entries.data;

    if (all === undefined) return undefined;
    if (needle.length === 0) return all;

    return all.filter(
      (entry) =>
        entry.code.toLowerCase().includes(needle) ||
        entry.display.toLowerCase().includes(needle),
    );
  }, [code, entries.data, needle]);

  /*
   * ⛔ `U-08`. The empty-state rule this set establishes: **exactly ONE empty state is visible
   * on screen at a time - the one that explains the NEAREST
   * obstacle**; a subordinate section shows none of its own until the main
   * obstacle is removed.
   *
   * It was violated literally here: on a clean database the registry list boundary
   * said "No registries yet", and the table under it said "Pick a registry above".
   * The second advice is impossible EXACTLY when the first is shown: there is nothing
   * to pick from. The entry list is subordinate to the registry list (without a registry
   * an entry does not exist), so it stays silent.
   *
   * ⚠ The condition is "data arrived AND is not empty", not `length > 0` over `?? []`:
   * while the list is in flight or failed, the boundary above shows the state, and "Pick a
   * registry" under a spinner or under an error is the same second empty state,
   * just for a different reason.
   */
  const hasRegistries = registries.data !== undefined && registries.data.length > 0;

  // ⛔ L9-18: under "through the user's eyes" simulation the server rejects EVERY non-GET (`ECR-SIM-0403`), and `can()` sees
  // the TARGET's permissions - without this condition the create/edit buttons stayed active and every action failed with `403`
  // (same as `SheetActions`, `RegistryDataPage`, `DataSourcesTable`). Reading (`usage`, export) remains.
  const simulation = session.data?.isSimulation === true;
  const canEditData = can(session.data, 'Registry.EditData') && !simulation;
  const canEditDefinition = can(session.data, 'Registry.EditDefinition') && !simulation;

  // D-211: External registry entries - only by sync from AF; editing opens for viewing.
  const externalReadOnly = isExternalRegistry(selected);

  /*
   * Columns of the entry list. Four plus actions - the `L5` limit (seven) with room to spare.
   *
   * ⛔ No `num`: it means a QUANTITY (right alignment,
   * digit separators, rounding to three decimals), and here there is no numeric
   * quantity at all. `parentEntryId` is an identifier, and it is exactly
   * the absence of `num` that keeps it on screen as `1234`, not `1,234`: a numeric
   * column field without `num` is shown by the set as is.
   */
  const columns: readonly DataTableColumn<RegistryEntryDto>[] = [
    { key: 'code', label: t('registries.code') },
    {
      key: 'display',
      label: t('registries.name'),

      /* ⛔ UI-audit-pass 8, lane4, item 5: a long string WITHOUT spaces (~570
         characters in "Name · English") stretched the cell, the table and the WHOLE
         page - navigation also shifted sideways. `.ecr-wrap-anywhere`
         (`motion.css`) lets the browser wrap such a string instead of
         stretching the layout; the full value remains readable, unlike
         an ellipsis.

         ⚠ The class moved from `<td>` to a node INSIDE the cell: the row
         markup is now drawn by the set, and the column does not pass it its own `className`.
         The property is the same - `overflow-wrap: anywhere` changes the
         row's minimum contribution to the layout regardless of which of the
         two nodes it is declared on. */
      render: (entry) => <span className="ecr-wrap-anywhere">{entry.display}</span>,
    },
    {
      key: 'parentEntryId',
      label: t('registries.parent'),

      // ⛔ `D15-06`: an element without data is not drawn - no dash and no
      // placeholder: the set leaves a `null` cell empty itself. A dash is
      // the claim "there is no parent", indistinguishable from "the field did not arrive".
    },
    // D-212: a non-temporal registry has no validity column.
    ...(selected?.isTemporal === true ? [{
      key: 'validity',
      label: t('registries.validity'),

      // ⛔ Without `sortValue` sorting of this column would silently do nothing:
      // `validity` is not a row field, and `row['validity']` is `undefined` for
      // every entry. The window order is defined by its START; empty edges
      // `compareKeys` sends to the end both ascending and descending.
      sortValue: (entry) => entry.validFrom,

      /* ⛔ The string concatenation was BROKEN INTO nodes, not replaced by `formatDate()`
         inside it. Both variants would give readable text, but a string has no
         attributes - the exact value would have nowhere to stay. Here it stays in
         the `dateTime` of each edge separately.

         ⚠ `dateOnly` in both: the contract returns `validFrom`/`validTo` as
         `Format: date` (`RegistryEntryDto`) - these are CALENDAR edges of the validity
         window, compared with the document day, not with the clock.
         "12:00 AM" would attribute to them a precision the data does not have. */
      render: (entry) =>
        (
        <>
          <Timestamp value={entry.validFrom} dateOnly fallback={Unbounded} />
          {' — '}
          <Timestamp value={entry.validTo} dateOnly fallback={Unbounded} />
        </>
      ),
    } as DataTableColumn<RegistryEntryDto>] : []),

    /*
     * ⚠ The actions column appears only with permission - exactly as before the move
     * (earlier an empty cell was always drawn; now there is simply no empty
     * column, `D15-06`). `sortable: false` is mandatory: buttons have
     * no scalar value, and a header with an empty label would become a
     * button WITHOUT a name and would fail `button-name` in the `a11y` gate.
     */
    ...(canEditData
      ? [
          {
            key: 'actions',
            label: '',
            sortable: false,
            render: (entry: RegistryEntryDto) => (
              <Group gap="xs" justify="flex-end">
                <Button size="xs" variant="subtle" onClick={() => setEditing(entry)}>
                  {t('registries.editEntry')}
                </Button>

                {/* ⚠ The validity window is a separate action, and it is what replaces
                    deletion: an entry referenced by cells is closed
                    by a date (`FV-8.5`). */}
                {selected?.isTemporal === true && (
                  <Button
                    size="xs"
                    variant="subtle"
                    disabled={externalReadOnly}
                    onClick={() => setValidity(entry)}
                  >
                    {t('registries.validity')}
                  </Button>
                )}

                {/* ⛔ Deletion had no button in the interface: the server
                    handler existed, checked the permission and counted references -
                    and was never called (directive #15, BE-01).

                    ⚠ The action here is SECOND in prominence after the validity window
                    on purpose: in most cases the right action is to close
                    by a date, and deletion is available only for an entry that nobody
                    has referenced yet. */}
                <Button
                  size="xs"
                  variant="subtle"
                  color="statusError"
                  disabled={externalReadOnly}
                  onClick={() => {
                    remove.reset();
                    setDeleting(entry);
                  }}
                >
                  {t('common.delete')}
                </Button>
              </Group>
            ),
          } satisfies DataTableColumn<RegistryEntryDto>,
        ]
      : []),

    /*
     * FV-8.14: an entry's "Where used" - a separate column (`rc814`). The permission is the same as for
     * `GET /registries/{code}/usage` (`Registry.EditDefinition`); the dialog is a lazy chunk.
     */
    ...(code !== null && can(session.data, 'Registry.EditDefinition')
      ? [
          {
            key: 'usage',
            label: t('registries.entryUsage.column'),
            sortable: false,
            render: (entry: RegistryEntryDto) => (
              <EntryUsageButton registryCode={code} entry={entry} siblings={entries.data ?? []} />
            ),
          } satisfies DataTableColumn<RegistryEntryDto>,
        ]
      : []),
  ];

  return (
    <>
      {/*
       * ⛔ Action row per the mockup (KIT.md): ONE primary action, no more than two secondary, the rest in
       * "More". Before this there were nine buttons in a row. The import, export and master-set switch
       * dialogs live OUTSIDE the header (below): the header loads the action cluster lazily, and a dialog with
       * its own state in the `actions` node would be mounted twice (the fallback node + the real one).
       *
       * ⚠ The permission and disabled state are the same as the separate buttons had: `New entry`/`Import CSV` - by
       * `Registry.EditData` and not for External; `New registry` - `Registry.EditDefinition`;
       * `Switch master source` - the dangerous `Integration.Manage`.
       */}
      <PageHeader
        // ✎ B-14 (P-1206-FULL-UI-PASS): the title of an open registry is its name, not the generic "Registries"
        // (the generic one is already in the "← back" above it). While the list is loading - the generic one, so as not to jump empty.
        title={selected === undefined ? t('registries.title') : localized(selected.nameL10n) || selected.code}
        back={{ label: t('registries.list.back'), href: '/admin/registries' }}
        moreLabel={t('registries.moreActions')}
        primary={
          // D-476 (AU F13 #827): External is a copy of the master source, creating an entry is not offered at all (not
          // a disabled button): the server will refuse anyway with `ECR-REG-0409` (`ExternalRegistryGuard`).
          selected !== undefined && canEditData && !externalReadOnly
            ? { label: t('registries.newEntry'), onClick: () => setEditing(null) }
            : undefined
        }
        secondary={[
          // FV-8.12: the registry data table editor (`rc812`) - the main editing path.
          ...(selected !== undefined
            ? [{ label: t('registries.data.open'), href: `/admin/registries/${encodeURIComponent(selected.code)}/entries` }]
            : []),
          // BE-24: bulk create/update of entries (the same permission as a manual upsert).
          ...(selected !== undefined && canEditData
            ? [{ label: t('registry.import.pick'), disabled: externalReadOnly, onClick: () => importRef.current?.pick() }]
            : []),
        ]}
        more={[
          // RT-16: export of entries valid on the same date as the list.
          ...(selected !== undefined ? [{ label: t('registries.export.button'), onClick: () => setExporting(true) }] : []),
          // FV-8.12: registry description - fields, relations, rules, mapping.
          ...(selected !== undefined
            ? [{ label: t('registries.constructor'), href: `/admin/registries/${encodeURIComponent(selected.code)}/definition` }]
            : []),
          // RT-25: which documents of open periods a registry edit will affect.
          ...(selected !== undefined
            ? [{ label: t('registries.impact.open'), href: `/admin/registries/${encodeURIComponent(selected.code)}/impact` }]
            : []),
          // Directive #11, T4: creating a NEW registry.
          ...(canEditDefinition ? [{ label: t('registries.newRegistry'), onClick: () => setCreating(true) }] : []),
          // FV-13.10: switching the master by a registry set.
          ...(can(session.data, 'Integration.Manage') && !simulation
            ? [{ label: t('registries.sourceSwitch'), onClick: () => setSwitching(true) }]
            : []),
        ]}
        actions={
          <FilterRow>
            <Select
              size="xs"
              miw={220}
              label={t('registries.title')}
              placeholder={t('registries.pick')}
              value={code}
              onChange={setCode}
              data={(registries.data ?? []).map((registry) => ({
                value: registry.code,
                label: `${localized(registry.nameL10n)} (${registry.code})`,
              }))}
            />

            {/* D-211: why the edit buttons are inactive - in words, not only by grey colour. */}
            {externalReadOnly && canEditData && (
              <Text size="xs" c="dimmed" maw={260} data-registry-external="read-only">
                {t('registries.externalReadOnly')}
              </Text>
            )}
          </FilterRow>
        }
      />

      {/* Managed dialogs of the "Import"/"Export"/"Switch master" items: they have no buttons of their own. */}
      {selected !== undefined && canEditData && (
        <RegistryImportPanel registryCode={selected.code} disabled={externalReadOnly} hideButton handleRef={importRef} />
      )}
      {selected !== undefined && (
        <RegistryExportButton
          registryCode={selected.code}
          asOf={asOf}
          opened={exporting}
          onClose={() => setExporting(false)}
        />
      )}
      {can(session.data, 'Integration.Manage') && !simulation && (
        <SourceKindSwitch
          registries={registries.data ?? []}
          opened={switching}
          onClose={() => setSwitching(false)}
        />
      )}

      {/*
       * ⛔ The registry list error is shown SEPARATELY from the entries error:
       * an unavailable list leaves the selection itself empty, and a silent emptiness in
       * it looks like "no registries".
       */}
      <AsyncBoundary<RegistryDefDto[]>
        isPending={registries.isPending}
        error={registries.error}
        data={registries.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('registries.empty')}
        emptyHint={t('registries.emptyHint')}
        onRetry={() => void registries.refetch()}
      >
        {() => null}
      </AsyncBoundary>

      {selected !== undefined && (
        <Group gap="xs" mb="sm">
          {/* ⚠ Registry attributes are visible next to the data: in a temporal one
              an entry has a validity window, and document rows that
              reference it become orphaned outside that window (FV-8.13). */}
          {selected.isTemporal && <Badge variant="light">{t('registries.temporal')}</Badge>}
          {selected.isHierarchical && <Badge variant="light">{t('registries.hierarchical')}</Badge>}
          <Text size="xs" c="dimmed">
            {/* D7: the catalog text is only "Fields" without {count}; we append the number ourselves. */}
            {`${t('registries.fields', { count: selected.fields.length })}: ${String(selected.fields.length)}`}
          </Text>
        </Group>
      )}

      {/*
       * ⚠ The filter row sits ABOVE the table and outside its states - unlike
       * the search field, which lived inside the "data" branch and disappeared with
       * it. This is not cosmetic: from the "filter found nothing" state one can exit
       * only by editing the filter, and a field that vanished with the rows left
       * the person at a dead end.
       *
       * ⚠ Drawn only with a selected registry: without it there is nothing to
       * filter, and a control without data is `D15-06`.
       */}
      {hasRegistries && code !== null && (
        <FilterBar
          search={{
            label: t('registries.search'),
            param: 'q',
            placeholder: t('registries.searchPlaceholder'),
          }}
          clearLabel={t('filters.clear')}
        />
      )}

      {/*
       * ⛔ `DataTable` replaces `AsyncBoundary` + `<Table>` TOGETHER with its own
       * "filter found nothing" switch: the set keeps the state wrapper
       * inside itself (the same `AsyncBoundary`, `skeleton="table"`).
       * Leaving an outer one alongside would mean two state switches for one
       * table - exactly the discrepancy whose elimination is why the table became a
       * component.
       *
       * ⛔ `L10`: the "empty" / "filter found nothing" difference MOVED, it
       * did not disappear. Earlier it was held by two different places - the wrapper's `emptyTitle` and
       * a separate `<Text>` under the table; now `filtered` holds it, and the list of
       * states became three, not two: "pick a registry" (no request made),
       * "the registry has no entries" (request made, empty), "nothing
       * found" (entries exist, the filter let none through).
       *
       * ⚠ Header sorting came with the set, and it was not here before: the first four
       * columns became clickable with `aria-sort`. The order on
       * open is the same one the server returned.
       *
       * ⚠ There is nowhere to pass `total`/`onShowMore` on this screen:
       * `GET …/entries` returns the full array without a cursor, so the "N / M" summary
       * is not drawn at all (`D15-06`).
       */}
      {/* ⛔ `U-08`: the subordinate table stays silent until the "no registries"
          obstacle is removed - see `hasRegistries` above. */}
      {hasRegistries && (
      <DataTable<RegistryEntryDto>
        columns={columns}
        rows={rows}
        rowKey={(entry) => String(entry.id)}
        isPending={code !== null && entries.isPending}
        error={entries.error}
        filtered={code !== null && needle.length > 0}
        emptyTitle={code === null ? t('registries.pick') : t('registries.noEntries')}
        emptyHint={code === null ? t('registries.pickHint') : t('registries.noEntriesHint')}
        noMatchTitle={t('registries.searchNoMatches')}
        onClearFilters={() => setQuery(null)}
        clearFiltersLabel={t('filters.clear')}
        onRetry={() => void entries.refetch()}
      />
      )}

      {selected !== undefined && (
        <LazyRegistryEntryEditor
          registry={selected}
          entry={editing ?? null}
          opened={editing !== undefined}
          onClose={() => setEditing(undefined)}
        />
      )}

      {/* Entry deletion confirmation and the "blocked" state - `DeleteEntryDialog` (lazy chunk). */}
      <LazyDeleteEntryDialog
        entry={deleting}
        error={remove.error}
        isPending={remove.isPending}
        isTemporal={selected?.isTemporal === true}
        onConfirm={(entry) => remove.mutate(entry.id, { onSuccess: () => setDeleting(null) })}
        onClose={() => setDeleting(null)}
        onValidity={(entry) => {
          setValidity(entry);
          setDeleting(null);
        }}
      />

      {/* ⚠ AFTER `LazyDeleteEntryDialog` on purpose: "Validity" from the deletion dialog closes it and opens this one in the same
          commit, and layout effects run in tree order. So `ConfirmModal` first returns focus to the row's "Delete"
          button, and only then does the wrapper's `useRestoreFocus` remember the opener - the same button, not "Validity"
          inside a dialog that disappears. */}
      <LazyValidityEditor
        registryCode={code ?? ''}
        entry={validity}
        onClose={() => setValidity(null)}
      />

      {/* ⛔ U-18: the dialog is extracted into `CreateRegistryModal` - the same
          contract as "New project" (asterisks, "Still needed", Cancel/Save). */}
      <LazyCreateRegistryModal
        opened={creating}
        onClose={() => setCreating(false)}
        onCreated={setCode}
      />

      {/* ✎ 29.11 (P-1129-REGDEL): archived ones are not in the list above - they can be restored or deleted only from here. */}
      {can(session.data, 'Registry.Delete') && !simulation && <ArchivedRegistriesList />}
    </>
  );
}
