import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Group, Select, Switch, Table, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EcrApiError, apiFetchResponse } from '@/api/client';
import { showApiError, showDone } from '@/shared/ui/notify';
import { useSession } from '@/shared/session/useSession';
import type { ReplaceGrantsRequest, ResourceGrantDto, RoleView } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { t } from '@/shared/i18n';
import { EmptyPath, ResourcePicker, type PickPath } from '@/pages/admin/grants/ResourcePicker';
import { roleLabel } from '@/features/security/roleLabel';
import { FilterInline, FilterRow } from '@/shared/ui/FilterBar';
import { StatStrip } from '@/shared/ui/StatStrip';
import { GrantLevelLadder } from '@/pages/admin/grants/GrantLevelLadder';
import {
  GrantLevels,
  ResourceKinds,
  grantLevelLabel,
  resourceKindLabel,
} from '@/pages/admin/grants/grantLabels';

/**
 * Resource grants of a role: exactly WHAT it opens access to.
 *
 * ⛔ The panel appeared after `A7-22`. Rights answer the question «what a person
 * can do», grants — «on what»; without the second answer the first opens nothing.
 * Until then nobody could create grants: the `sec.ResourceGrant` table existed since
 * Stage 3, the rule «IsDeny always wins» was implemented in reading, and
 * there was nothing to write a grant with. A user with all 38 rights saw an EMPTY
 * project list.
 *
 * ⚠ The set is saved AS A WHOLE, not record by record. Grants are the answer to the
 * question «what does this role cover», and it must be visible at a glance;
 * partial edits leave a state in which the source of access cannot be restored
 * (FR-6.6).
 *
 * ⛔ Audit U6: the draft used to be overwritten by EVERY server response
 * (role change, background refetch) — unsaved grants disappeared silently. Now the
 * draft has a «changed» flag registered in `UnsavedGuard`, switching the
 * role with unsaved changes asks for confirmation, and a refetch does not touch the changed
 * draft.
 *
 * ⛔ Set version: `GET` returns it in `ETag`, `PUT` carries it in `If-Match`.
 * A stale one — `409 ECR-SEC-0409`: the set is re-read, the draft stays, and
 * above the table — an explanation and «Reset» (see `seed.etag`).
 */

interface DraftRow {
  /** Stable row key for React: the index shifts on deletion. */
  readonly key: number;
  readonly grant: ResourceGrantDto;
  readonly path: PickPath;
}

interface Seed {
  readonly roleId: number;
  readonly grants: readonly ResourceGrantDto[];
  /**
   * The set version the draft started from (`ETag` of the `GET`/`PUT` response) —
   * exactly that is carried by `If-Match`. ⛔ Not the version of the LAST server response: a background
   * refetch does not touch a changed draft, and if `If-Match` took the fresh version,
   * saving would silently overwrite someone else's edit that the person did not see.
   */
  readonly etag: string | null;
}

/**
 * Role grants together with the set version from the `ETag` header. ⚠ Not the shape of the server
 * body (that is `ResourceGrantDto[]` from `schema.d.ts`), but a client pair
 * «body + header».
 */
interface LoadedGrants {
  readonly grants: ResourceGrantDto[];
  readonly etag: string | null;
}

async function fetchGrants(roleId: number): Promise<LoadedGrants> {
  const response = await apiFetchResponse(`/api/v1/roles/${roleId}/grants`);

  return { grants: (await response.json()) as ResourceGrantDto[], etag: response.headers.get('ETag') };
}

/**
 * Whether this is a refusal because of a stale set version (`ECR-SEC-0409` with the current
 * version in `details.version`), and not another security conflict of the same code
 * (duplicate resource in the set).
 */
function isStaleGrants(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.status === 409 &&
    error.problem.errorCode === 'ECR-SEC-0409' &&
    typeof error.problem.extensions2?.['version'] === 'string'
  );
}


/** Canonical form of the set: order and `resourceName` are not a change. */
function canonical(grants: readonly ResourceGrantDto[]): string {
  return grants
    .map((g) => `${g.resourceKind}:${String(g.resourceId)}:${g.level}:${String(g.isDeny)}`)
    .sort()
    .join('|');
}

function sameGrants(a: readonly ResourceGrantDto[], b: readonly ResourceGrantDto[]): boolean {
  return canonical(a) === canonical(b);
}

/**
 * Strip indicators above the role grants (UI-37, mockup `secGrants` `stats`).
 *
 * ⚠ Not «direct / to AD groups / inherited», as in the mockup: the grant subject is
 * a role, the set is replaced as a whole (`D15-15`), and there are no inherited grants or grants
 * to AD groups in the response. We took what is in `ResourceGrantDto`.
 */
type GrantStat = 'deny' | 'manage' | 'unresolved';

function matchesStat(grant: ResourceGrantDto, stat: string | null): boolean {
  switch (stat) {
    case 'deny':
      return grant.isDeny;
    case 'manage':
      return grant.level === 'Manage';
    case 'unresolved':
      return grant.resourceName === null;
    default:
      return true;
  }
}

/** Search by grant row: resource name, kind, level (code and label), id. */
function matchesSearch(grant: ResourceGrantDto, query: string): boolean {
  const needle = query.trim().toLocaleLowerCase();
  if (needle === '') return true;

  return [
    grant.resourceName ?? '',
    grant.resourceKind,
    resourceKindLabel(grant.resourceKind),
    grant.level,
    grantLevelLabel(grant.level),
    String(grant.resourceId),
  ].some((part) => part.toLocaleLowerCase().includes(needle));
}

export function GrantsPanel({ roles }: { roles: RoleView[] }): JSX.Element {
  const [roleId, setRoleId] = useState<number | null>(null);
  const [rows, setRows] = useState<DraftRow[]>([]);
  const [seed, setSeed] = useState<Seed | null>(null);
  // `undefined` — no question; `null` — the person wants to clear the role selection.
  const [pendingRole, setPendingRole] = useState<number | null | undefined>(undefined);
  // ⛔ Save refused with `409`: someone else changed the set. The draft stays,
  // the baseline is already the fresh server set; the person decides.
  const [conflict, setConflict] = useState(false);
  const nextKey = useRef(0);
  // ⚠ The strip filter and search only HIDE rows: the draft and saving
  // work with all of them. Panel state, not the address: the panel is an editor of a draft
  // that does not itself live in the address, and a filter restores nothing without it.
  const [stat, setStat] = useState<string | null>(null);
  const [search, setSearch] = useState<string | null>(null);
  const queryClient = useQueryClient();
  /*
   * ⛔ L9-18: under simulation the server rejects any `PUT` (`ECR-SIM-0403`) — grants are view-only:
   * no «Add»/«Save»/«Remove», fields are immutable. The role can be selected.
   */
  const readOnly = useSession().data?.isSimulation === true;

  const grants = useQuery({
    queryKey: ['grants', roleId],
    queryFn: () => fetchGrants(roleId ?? 0),
    enabled: roleId !== null,
  });

  const draft = rows.map((row) => row.grant);
  const seeded = seed !== null && seed.roleId === roleId;
  const dirty = seeded && !sameGrants(draft, seed.grants);
  const incomplete = rows.some((row) => row.grant.resourceId <= 0);

  // ⚠ Snapshot for the effect and for `UnsavedGuard`: both read the current state at
  // the moment of the call, not the one that was at declaration.
  const latest = useRef({ draft, dirty, seed });
  useEffect(() => {
    latest.current = { draft, dirty, seed };
  });

  useEffect(
    () =>
      registerUnsavedSource('grants', {
        hasUnsaved: () => latest.current.dirty,
      }),
    [],
  );

  /*
   * ⛔ The server response fills the draft only when there is nothing in it
   * to lose: another role, not yet filled, not changed — or already equal to
   * the response. A changed draft is NOT overwritten by a background refetch (window focus, invalidation):
   * that used to be a silent loss of unsaved grants (U6).
   */
  useEffect(() => {
    if (roleId === null || grants.data === undefined) return;

    const current = latest.current;
    const sameRole = current.seed?.roleId === roleId;
    if (sameRole && current.dirty && !sameGrants(current.draft, grants.data.grants)) return;

    setRows(grants.data.grants.map((grant) => ({ key: nextKey.current++, grant, path: EmptyPath })));
    setSeed({ roleId, grants: grants.data.grants, etag: grants.data.etag });
    setConflict(false);
  }, [grants.data, roleId]);

  const save = useMutation({
    /*
     * ⛔ `If-Match` is the version THIS draft started from (`seed.etag`).
     * Without it two administrators of the same role silently overwrote each other's sets:
     * a full replacement leaves nothing of someone else's edit.
     */
    mutationFn: async (next: { roleId: number; grants: ResourceGrantDto[]; etag: string | null }) => {
      const response = await apiFetchResponse(`/api/v1/roles/${next.roleId}/grants`, {
        method: 'PUT',
        body: JSON.stringify({ grants: next.grants } satisfies ReplaceGrantsRequest),
        ...(next.etag === null ? {} : { headers: { 'If-Match': next.etag } }),
      });

      return response.headers.get('ETag');
    },
    onSuccess: async (etag, next) => {
      // ⚠ The saved one becomes the new baseline BEFORE the re-read: otherwise a response
      // that differs only in order or name would leave the draft «changed».
      setSeed((prev) =>
        prev?.roleId === next.roleId ? { roleId: next.roleId, grants: next.grants, etag } : prev,
      );
      setConflict(false);
      await queryClient.invalidateQueries({ queryKey: ['grants', next.roleId] });
      showDone(t('grants.saved'));
    },
    onError: async (error, next) => {
      // ⛔ `X-08`: `error.message` stood here — the raw server `detail`
      // (in Ukrainian without `messageKey`). The same parsing as everywhere.
      showApiError(error);
      if (!isStaleGrants(error)) return;

      // ⚠ Re-read the set but do NOT touch the draft: it is the person's work.
      // The fresh set becomes the baseline (and its version — the next
      // `If-Match`), so the next «Save» is a conscious replacement of someone else's
      // edit, and «Reset» shows what is there now.
      const fresh = await queryClient.fetchQuery({
        queryKey: ['grants', next.roleId],
        queryFn: () => fetchGrants(next.roleId),
        staleTime: 0,
      });
      setSeed((prev) =>
        prev?.roleId === next.roleId ? { roleId: next.roleId, grants: fresh.grants, etag: fresh.etag } : prev,
      );
      setConflict(!sameGrants(latest.current.draft, fresh.grants));
    },
  });

  function switchRole(next: number | null): void {
    setRoleId(next);
    setRows([]);
    setSeed(null);
    setConflict(false);
  }

  function discardDraft(): void {
    if (seed === null) return;
    setRows(seed.grants.map((grant) => ({ key: nextKey.current++, grant, path: EmptyPath })));
    setConflict(false);
  }

  function requestRole(next: number | null): void {
    if (next === roleId) return;
    if (dirty) setPendingRole(next);
    else switchRole(next);
  }

  function replace(key: number, change: (row: DraftRow) => DraftRow): void {
    setRows((prev) => prev.map((row) => (row.key === key ? change(row) : row)));
  }

  /*
   * ⛔ A row without a selected resource (`resourceId` 0, just added) is visible
   * ALWAYS: otherwise «Add grant» under an active search would add a row the
   * person does not see, and «Save» would stay disabled with no visible reason.
   */
  const visible = (row: DraftRow): boolean =>
    row.grant.resourceId <= 0 || (matchesStat(row.grant, stat) && matchesSearch(row.grant, search ?? ''));
  const filtered = stat !== null || (search ?? '') !== '';
  const shownCount = rows.filter(visible).length;
  const count = (which: GrantStat): number => rows.filter((row) => matchesStat(row.grant, which)).length;

  return (
    <>
      <FilterRow mb="sm">
        <Select
          size="xs"
          miw={200}
          label={t('security.role')}
          placeholder={t('grants.pickRole')}
          data={roles.map((r) => ({ value: String(r.id), label: roleLabel(r) }))}
          value={roleId === null ? null : String(roleId)}
          onChange={(value) => requestRole(value === null ? null : Number(value))}
        />

        {roleId !== null && !readOnly && (
          <>
            <Button
              variant="default"
              onClick={() =>
                setRows((prev) => [
                  ...prev,
                  {
                    key: nextKey.current++,
                    grant: { resourceKind: 'Project', resourceId: 0, level: 'Read', isDeny: false },
                    path: EmptyPath,
                  },
                ])
              }
            >
              {t('grants.add')}
            </Button>

            {/* ⛔ Blocked until the draft is filled with the response FOR THIS
                role (otherwise saving would replace the real grants with someone else's
                or with nothing), while it has no changes, and while at least one row has no
                selected resource (`resourceId` 0 — a grant «on nothing»). */}
            <Button
              loading={save.isPending}
              disabled={grants.isPending || Boolean(grants.error) || !seeded || !dirty || incomplete}
              onClick={() => save.mutate({ roleId, grants: draft, etag: seed?.etag ?? null })}
            >
              {t('common.save')}
            </Button>

            {dirty && (
              <FilterInline>
                <Text size="xs" c="dimmed" fs="italic" data-testid="grants-unsaved">
                  {incomplete ? t('grants.pickResourceFirst') : t('grants.unsaved')}
                </Text>
              </FilterInline>
            )}
          </>
        )}
      </FilterRow>

      {roleId !== null && conflict && (
        <Group mb="xs" gap="xs" data-testid="grants-conflict">
          <Text size="xs" c="statusError" role="alert">
            {t('grants.conflict')}
          </Text>
          <Button size="xs" variant="default" onClick={discardDraft}>
            {t('grants.discardVerb')}
          </Button>
        </Group>
      )}

      {/* ⚠ D-207 item 2: the project picker shows ALL projects (code and name), not
          only the available ones — the former hint `grants.projectsScopeHint` about
          «only available» became untrue. */}
      {roleId !== null && (
        <Text size="xs" c="dimmed" mb="xs">
          {t('grants.projectsCatalogHint')}
        </Text>
      )}

      {/* ✎ UI-37: indicator strip and search above grants (mockup `secGrants`:
          `stats` + `search`). Only when there is something to filter. */}
      {roleId !== null && rows.length > 0 && (
        <div data-testid="grants-filters">
          <StatStrip
            label={t('grants.stats')}
            items={[
              { id: 'all', label: t('grants.stat.all'), value: rows.length, filter: false },
              { id: 'deny', label: t('grants.stat.deny'), value: count('deny') },
              { id: 'manage', label: t('grants.stat.manage'), value: count('manage') },
              { id: 'unresolved', label: t('grants.stat.unresolved'), value: count('unresolved'), tone: 'warning' },
            ]}
            active={stat}
            onSelect={setStat}
          />
          <FilterRow mt="xs" mb="sm">
          <TextInput
            size="xs"
            miw={240}
            type="search"
            aria-label={t('grants.search')}
            placeholder={t('grants.searchPlaceholder')}
            value={search ?? ''}
            onChange={(event) => setSearch(event.currentTarget.value)}
          />
          {filtered && (
            <FilterInline>
              <Text size="xs" c="dimmed" data-testid="grants-shown">
                {t('common.shownOf', { shown: shownCount, total: rows.length })}
              </Text>
            </FilterInline>
          )}
          </FilterRow>
        </div>
      )}

      {/*
       * ⚠ The list is edited as a DRAFT (`rows`), and the loaded value
       * only fills it. So the wrapper looks at the query, and the table draws
       * the draft: otherwise a just-added row would vanish until saved.
       *
       * ⛔ The empty state does NOT hide the «add» button: a role without grants is
       * an ordinary start of work, not a failure (`A7-22`).
       */}
      <AsyncBoundary<ResourceGrantDto[]>
        isPending={roleId !== null && grants.isPending}
        error={grants.error}
        data={roleId === null ? undefined : grants.data?.grants}
        isEmpty={() => rows.length === 0}
        emptyTitle={roleId === null ? t('grants.pickRole') : t('grants.empty')}
        emptyHint={roleId === null ? t('grants.pickRoleHint') : t('grants.emptyHint')}
        skeleton="table"
        onRetry={() => void grants.refetch()}
      >
        {() => (
        <>
        <Table striped withTableBorder className="ecr-sticky-head">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('grants.kind')}</Table.Th>
              <Table.Th>{t('grants.target')}</Table.Th>
              <Table.Th>{t('grants.resourceName')}</Table.Th>
              <Table.Th>{t('grants.level')}</Table.Th>
              <Table.Th>{t('grants.deny')}</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row, index) => {
              // ⚠ The index is from the WHOLE draft, not the filtered one: it is the number in the
              // field's `aria-label` («Project 1»), and it must not jump because of search.
              if (!visible(row)) return null;
              const { grant } = row;

              return (
              <Table.Tr key={row.key}>
                <Table.Td>
                  {/*
                   * ⚠ Here `aria-label`, not `label`: the label already stands in the
                   * column header, but the screen reader does NOT associate `<th>` with a field
                   * inside `<td>`.
                   */}
                  <Select
                    size="xs"
                    miw={110}
                    aria-label={`${t('grants.kind')} ${index + 1}`}
                    data={ResourceKinds.map((kind) => ({ value: kind, label: resourceKindLabel(kind) }))}
                    value={grant.resourceKind}
                    readOnly={readOnly}
                    onChange={(value) =>
                      value !== null &&
                      replace(row.key, (r) => ({
                        ...r,
                        grant: { ...withoutResourceName(r.grant), resourceKind: value as never, resourceId: 0 },
                      }))
                    }
                  />
                </Table.Td>
                <Table.Td>
                  <ResourcePicker
                    index={index}
                    kind={grant.resourceKind}
                    resourceId={grant.resourceId}
                    path={row.path}
                    readOnly={readOnly}
                    onChange={({ resourceId, code, path }) =>
                      replace(row.key, (r) => {
                        const base = { ...withoutResourceName(r.grant), resourceId };

                        return { ...r, path, grant: code === null ? base : { ...base, resourceName: code } };
                      })
                    }
                  />
                </Table.Td>
                <Table.Td>
                  {/*
                   * ⚠ The name is from the server (Q-299) or from the resource just selected in
                   * the picker. `undefined` — resource not yet selected (not an
                   * error); `null` — the server looked and did not find (the resource
                   * was deleted or the id is wrong), and this is shown explicitly.
                   */}
                  {grant.resourceName === null ? (
                    <Text size="xs" c="statusError" fs="italic">
                      {t('grants.resourceNameUnknown')}
                    </Text>
                  ) : grant.resourceName === undefined ? (
                    <Text size="xs" c="dimmed">
                      —
                    </Text>
                  ) : (
                    <Text size="xs">{grant.resourceName}</Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Group gap="xs" wrap="nowrap">
                  <Select
                    size="xs"
                    miw={110}
                    aria-label={`${t('grants.level')} ${index + 1}`}
                    data={GrantLevels.map((level) => ({ value: level, label: grantLevelLabel(level) }))}
                    value={grant.level}
                    readOnly={readOnly}
                    onChange={(value) =>
                      value !== null &&
                      replace(row.key, (r) => ({ ...r, grant: { ...r.grant, level: value as never } }))
                    }
                  />
                  {/* ✎ UI-37: level scale (mockup `ladder()`); the word is already in the field. */}
                  <GrantLevelLadder level={grant.level} deny={grant.isDeny} withLabel={false} />
                  </Group>
                </Table.Td>
                <Table.Td>
                  {/* ⚠ A deny overrides any allow of any level
                      (FV-6.6) — so it is a separate toggle, not a «level
                      None»: level and deny are different things. */}
                  <Switch
                    size="xs"
                    aria-label={`${t('grants.deny')} ${index + 1}`}
                    checked={grant.isDeny}
                    disabled={readOnly}
                    onChange={(event) => {
                      const isDeny = event.currentTarget.checked;
                      replace(row.key, (r) => ({ ...r, grant: { ...r.grant, isDeny } }));
                    }}
                  />
                </Table.Td>
                <Table.Td>
                  {!readOnly && (
                    <Button
                      size="xs"
                      color="statusError"
                      variant="subtle"
                      onClick={() => setRows((prev) => prev.filter((r) => r.key !== row.key))}
                    >
                      {t('grants.remove')}
                    </Button>
                  )}
                </Table.Td>
              </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
        {shownCount === 0 && (
          <Text size="sm" c="dimmed" mt="sm" data-testid="grants-no-match">
            {t('grants.noMatch')}
          </Text>
        )}
        </>
        )}
      </AsyncBoundary>

      <ConfirmModal
        opened={pendingRole !== undefined}
        title={t('grants.discardTitle', { role: roleLabel(roles.find((r) => r.id === roleId)) })}
        text={t('grants.discardText')}
        verb={t('grants.discardVerb')}
        onClose={() => setPendingRole(undefined)}
        onConfirm={() => {
          if (pendingRole !== undefined) switchRole(pendingRole);
          setPendingRole(undefined);
        }}
      />
    </>
  );
}

/**
 * Removes `resourceName` from the grant before editing the draft's kind/id.
 *
 * ⚠ Not `{ ...grant, resourceName: undefined }`: the field in the type is `string | null`
 * (not `| undefined`), and `exactOptionalPropertyTypes` rejects such an
 * assignment at the type level. This is not cosmetic — the old resolved name must not
 * stay visible under a CHANGED kind/id: it no longer describes this row.
 */
function withoutResourceName(grant: ResourceGrantDto): Omit<ResourceGrantDto, 'resourceName'> {
  const { resourceName: _ignored, ...rest } = grant;
  return rest;
}
