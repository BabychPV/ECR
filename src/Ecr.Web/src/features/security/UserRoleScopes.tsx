import { Suspense, lazy, type JSX } from 'react';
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

/**
 * Області дії ролей користувача у формі доступу (ФВ-6.14, D-214).
 *
 * ⛔ `PUT /users/{id}/roles` зі словником `scopes` — ПОВНА відповідь: роль без
 * запису в ньому діє в усіх проєктах. Слати його, не прочитавши збережених
 * областей, означало б мовчки знімати їх. Тому:
 * - області читаються з `GET /users/{id}/role-assignments`;
 * - не прочиталися (або збережена область зіпсована) — поля немає, і словник
 *   НЕ шлеться: сервер тоді зберігає області як є;
 * - словник шлеться лише коли область справді змінили. Незмінений словник
 *   дорівнює відсутньому, а зайва перевірка `Manage` на кожен проєкт
 *   області відмовила б адміністраторові, що міняв лише пошту.
 */

/** Код ролі → область; немає запису чи порожні проєкти — усі проєкти. */
export type ScopeDraft = Readonly<Record<string, ScopeEntry>>;

type ScopeState = 'pending' | 'ready' | 'unavailable' | 'unreadable';

/** Збережені області БЕЗСТРОКОВИХ призначень — тих, якими керує форма. */
export function useUserRoleScopes(userId: number | null): { baseline: ScopeDraft; state: ScopeState } {
  const query = useQuery({
    queryKey: ['user-role-assignments', userId],
    // ⚠ Шлях літералом: сторож `EndpointCoverageTests` шукає споживача за текстом.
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
    // ✎ P-1201-DEPUTY: область строкового призначення — теж база: роль, яку повертають у форму («Change»/«Re-assign»),
    // не має мовчки стати роллю на всі проєкти, коли словник `scopes` шлеться через іншу роль.
    if (row.scope == null || (dated(row) && permanent.has(row.roleCode))) continue;

    // ⛔ Порожній перелік від сервера — зіпсована область, роль не діє ніде.
    // Показати її «усіма проєктами» і зберегти так — розширити права мовчки.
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

/** Чи всі області обраних ролей можна надіслати (межі періодів — періоди). */
export function scopesValid(selected: readonly string[], draft: ScopeDraft): boolean {
  return selected.every((code) => scopeValid(draft[code] ?? EmptyScope));
}

/**
 * Словник `scopes` для `PUT …/roles`; `undefined` — поле не шлеться (області
 * зберігаються сервером як є).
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

/** Строк ролі у формі, `yyyy-MM-dd`; `null` — без межі. */
export interface RoleDates {
  readonly from: string | null;
  readonly to: string | null;
}

/** Код ролі → строк; немає запису — безстрокова. */
export type DatesDraft = Readonly<Record<string, RoleDates>>;

export const NoDates: RoleDates = { from: null, to: null };

/** «З» пізніше за «по» (`yyyy-MM-dd` порівнюється як рядок; рівні дозволені — останній день включно). */
function datesReversed(dates: RoleDates): boolean {
  return dates.from !== null && dates.to !== null && dates.from > dates.to;
}

export function datesValid(selected: readonly string[], draft: DatesDraft): boolean {
  return selected.every((code) => !datesReversed(draft[code] ?? NoDates));
}

/** Словник `validity` для `PUT …/roles`; `undefined` — жодної дати (усі ролі форми безстрокові, як і без поля). */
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

/* Лінивий чанк поля дати — як у `GroupAssignmentsPanel` (бюджет маршруту). */
const DateInput = lazy(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateInput }));

/**
 * ✎ P-1201-OWNER-ROLE / -DEPUTY (AC-7): строк дії кожної обраної ролі — тими самими полями й текстами, що у групи AD. Дати є
 * завжди, навіть коли області не прочиталися: вони від областей не залежать.
 */
export function RoleDateFields({
  selected,
  draft,
  onChange,
  roleName = (code) => code,
}: {
  selected: readonly string[];
  draft: DatesDraft;
  /** Назва ролі для підписів полів (`roleLabel`); без неї — код. */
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
  /** Назва ролі для підписів полів (`roleLabel`); без неї — код. */
  roleName?: ((code: string) => string) | undefined;
  /** Чи роль - адміністратор усього: область їй не задається (лише підказка). */
  administratorRole?: ((code: string) => boolean) | undefined;
  /** Чи роль діє лише на проєкти цілком (супервізор, заступник власника). */
  documentRole?: ((code: string) => boolean) | undefined;
  draft: ScopeDraft;
  state: ScopeState;
  /** Відмова сервера, прив'язана до ролі: код → текст. */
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
