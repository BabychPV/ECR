import { Suspense, type JSX } from 'react';
import { Group, Skeleton, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { RoleScopeDto, UserRoleAssignmentView } from '@/api/types';
import { formatDateOnly, parseDateOnly } from '@/shared/format';
import { t } from '@/shared/i18n';
import {
  EmptyScope,
  ScopeFields,
  ScopeGlobalWarning,
  ScopeNarrowedWarning,
  ScopeSummary,
  scopeFromDto,
  scopeToDto,
  scopeValid,
  useGrantableProjects,
  useProjectSheets,
  type ScopeEntry,
} from './roleScope';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * Scopes of a user's roles in the access form (FR-6.14, D-214).
 *
 * ⛔ `PUT /users/{id}/roles` with a `scopes` dictionary is the FULL answer: a role without
 * an entry in it applies in all projects. Sending it without having read the stored
 * scopes would silently remove them. Therefore:
 * - scopes are read from `GET /users/{id}/role-assignments`;
 * - if they were not read (or a stored scope is corrupted) — there is no field, and the dictionary
 *   is NOT sent: the server then keeps the scopes as they are;
 * - the dictionary is sent only when a scope was actually changed. An unchanged dictionary
 *   equals an absent one, and the extra `Manage` check on every project of the
 *   scope would refuse an administrator who changed only the mail.
 */

/** Role code → scope; no entry or empty projects — all projects. */
export type ScopeDraft = Readonly<Record<string, ScopeEntry>>;

type ScopeState = 'pending' | 'ready' | 'unavailable' | 'unreadable';

/** Stored scopes of OPEN-ENDED assignments — those managed by the form. */
export function useUserRoleScopes(userId: number | null): { baseline: ScopeDraft; state: ScopeState } {
  const query = useQuery({
    queryKey: ['user-role-assignments', userId],
    // ⚠ The path is a literal: the `EndpointCoverageTests` guard looks for the consumer by text.
    queryFn: () => apiFetch<UserRoleAssignmentView[]>(`/api/v1/users/${userId ?? 0}/role-assignments`),
    enabled: userId !== null,
  });

  if (query.isPending) return { baseline: {}, state: 'pending' };
  if (query.isError || !Array.isArray(query.data)) return { baseline: {}, state: 'unavailable' };

  const baseline: Record<string, ScopeEntry> = {};
  let unreadable = false;

  const rows = query.data.filter((row) => typeof row === 'object' && row !== null && typeof row.roleCode === 'string');
  const dated = (row: UserRoleAssignmentView): boolean => row.validFrom != null || row.validTo != null;
  const permanent = new Set(rows.filter((row) => !dated(row)).map((row) => row.roleCode));

  for (const row of rows) {
    // ✎ P-1201-DEPUTY: the scope of a time-limited assignment is a base too: a role that is returned to the form ("Change"/"Re-assign"),
    // must not silently become a role over all projects when the `scopes` dictionary is sent through another role.
    if (row.scope == null || (dated(row) && permanent.has(row.roleCode))) continue;

    // ⛔ An empty list from the server is a corrupted scope, the role applies nowhere.
    // Showing it as "all projects" and saving it that way would widen rights silently.
    if (row.scope.projects.length === 0) unreadable = true;

    baseline[row.roleCode] = scopeFromDto(row.scope);
  }

  return { baseline, state: unreadable ? 'unreadable' : 'ready' };
}

function pick(selected: readonly string[], draft: ScopeDraft): Record<string, RoleScopeDto> {
  const result: Record<string, RoleScopeDto> = {};
  for (const code of [...selected].sort()) {
    const dto = scopeToDto(draft[code] ?? EmptyScope);
    if (dto !== null) result[code] = dto;
  }

  return result;
}

/** Whether all scopes of the selected roles can be sent (period bounds are periods). */
export function scopesValid(selected: readonly string[], draft: ScopeDraft): boolean {
  return selected.every((code) => scopeValid(draft[code] ?? EmptyScope));
}

/**
 * The `scopes` dictionary for `PUT …/roles`; `undefined` — the field is not sent (scopes
 * are kept by the server as they are).
 */
export function scopesToSend(
  selected: readonly string[],
  draft: ScopeDraft,
  baseline: ScopeDraft,
  state: ScopeState,
): Record<string, RoleScopeDto> | undefined {
  if (state !== 'ready') return undefined;

  const next = pick(selected, draft);

  return JSON.stringify(next) === JSON.stringify(pick(selected, baseline)) ? undefined : next;
}

/** The role's term in the form, `yyyy-MM-dd`; `null` — no bound. */
export interface RoleDates {
  readonly from: string | null;
  readonly to: string | null;
}

/** Role code → term; no entry — open-ended. */
export type DatesDraft = Readonly<Record<string, RoleDates>>;

export const NoDates: RoleDates = { from: null, to: null };

/** "From" is later than "To" (`yyyy-MM-dd` is compared as a string; equal values are allowed — the last day is inclusive). */
function datesReversed(dates: RoleDates): boolean {
  return dates.from !== null && dates.to !== null && dates.from > dates.to;
}

export function datesValid(selected: readonly string[], draft: DatesDraft): boolean {
  return selected.every((code) => !datesReversed(draft[code] ?? NoDates));
}

/** The `validity` dictionary for `PUT …/roles`; `undefined` — no dates at all (all form roles are open-ended, as without the field). */
export function validityToSend(
  selected: readonly string[],
  draft: DatesDraft,
): Record<string, { validFrom: string | null; validTo: string | null }> | undefined {
  const result: Record<string, { validFrom: string | null; validTo: string | null }> = {};
  for (const code of [...selected].sort()) {
    const { from, to } = draft[code] ?? NoDates;
    if (from !== null || to !== null) result[code] = { validFrom: from, validTo: to };
  }

  return Object.keys(result).length === 0 ? undefined : result;
}

/* Lazy chunk of the date field — as in `GroupAssignmentsPanel` (route budget). */
const DateInput = lazyPart(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

/**
 * ✎ P-1201-OWNER-ROLE / -DEPUTY (AC-7): the term of each selected role — with the same fields and texts as for an AD group. Dates are
 * always there, even when scopes were not read: they do not depend on scopes.
 */
export function RoleDateFields({
  selected,
  draft,
  onChange,
  roleName = (code) => code,
}: {
  selected: readonly string[];
  draft: DatesDraft;
  /** Role name for field labels (`roleLabel`); without it — the code. */
  roleName?: ((code: string) => string) | undefined;
  onChange: (code: string, dates: RoleDates) => void;
}): JSX.Element | null {
  if (selected.length === 0) return null;

  return (
    <Stack gap="xs" mt="sm">
      <Text size="sm" fw={600}>
        {t('security.roleDates')}
      </Text>
      <Text size="xs" c="dimmed">
        {t('security.roleDatesHint')} {t('security.roleDatesZoneHint')}
      </Text>
      <Suspense fallback={<Skeleton height={60} />}>
        {selected.map((code) => {
          const dates = draft[code] ?? NoDates;

          return (
            <Group key={code} align="flex-start" gap="xs" wrap="wrap">
              <DateInput
                label={`${t('groupRoles.validFrom')} · ${roleName(code)}`}
                clearable
                value={parseDateOnly(dates.from)}
                onChange={(value: Date | null) => onChange(code, { ...dates, from: formatDateOnly(value) })}
              />
              <DateInput
                label={`${t('groupRoles.validTo')} · ${roleName(code)}`}
                clearable
                value={parseDateOnly(dates.to)}
                onChange={(value: Date | null) => onChange(code, { ...dates, to: formatDateOnly(value) })}
                error={datesReversed(dates) ? t('groupRoles.validityOrder') : undefined}
              />
            </Group>
          );
        })}
      </Suspense>
    </Stack>
  );
}

export function RoleScopeFields({
  selected,
  documentRole,
  administratorRole,
  draft,
  state,
  error,
  onChange,
  roleName = (code) => code,
}: {
  selected: readonly string[];
  /** Role name for field labels (`roleLabel`); without it — the code. */
  roleName?: ((code: string) => string) | undefined;
  /** Whether the role is an administrator of everything: no scope is set for it (hint only). */
  administratorRole?: ((code: string) => boolean) | undefined;
  /** Whether the role applies only to whole projects (supervisor, owner's deputy). */
  documentRole?: ((code: string) => boolean) | undefined;
  draft: ScopeDraft;
  state: ScopeState;
  /** Server refusal bound to a role: code → text. */
  error: { readonly code: string; readonly text: string } | null;
  onChange: (code: string, scope: ScopeEntry) => void;
}): JSX.Element | null {
  const enabled = state === 'ready' && selected.length > 0;
  const { projects } = useGrantableProjects(enabled);
  const { sheets } = useProjectSheets(enabled);

  if (state === 'pending' || selected.length === 0) return null;

  if (state !== 'ready') {
    return (
      <Text size="sm" c="dimmed" mt="xs" data-scope-state={state}>
        {t(state === 'unreadable' ? 'security.scopeUnreadable' : 'security.scopeUnavailable')}
      </Text>
    );
  }

  const entries = selected.map((code) => draft[code] ?? EmptyScope);
  const scoped = entries.some((entry) => entry.projects.length > 0);
  const narrowed = entries.some(
    (entry) => entry.projects.length > 0 && (entry.sheets.length > 0 || entry.from.trim() !== '' || entry.to.trim() !== ''),
  );

  return (
    <Stack gap="xs" mt="sm">
      {selected.map((code) => {
        const entry = draft[code] ?? EmptyScope;

        if (administratorRole?.(code) === true) {
          return (
            <Text key={code} size="sm" c="dimmed" data-testid="scope-admin-role">
              {`${roleName(code)}: ${t('security.adminRoleNoScope')}`}
            </Text>
          );
        }

        return (
          <Stack key={code} gap="xs">
            <ScopeFields
              value={entry}
              onChange={(next) => onChange(code, next)}
              projects={projects}
              sheets={sheets}
              suffix={roleName(code)}
              documentRole={documentRole?.(code)}
              error={error?.code === code ? error.text : undefined}
            />
            {entry.projects.length === 0 && (
              <div>
                <ScopeSummary projectIds={null} projects={projects} />
              </div>
            )}
          </Stack>
        );
      })}
      {scoped && <ScopeGlobalWarning />}
      {narrowed && <ScopeNarrowedWarning />}
    </Stack>
  );
}
