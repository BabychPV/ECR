import type { JSX } from 'react';
import { Badge, Button, Group, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { UserRoleAssignmentView } from '@/api/types';
import { formatDate } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';

/**
 * Term-limited role assignments in the access form — above all those that have EXPIRED.
 *
 * ⛔ P1 (human 08.11, correlation e16184de): the form was built only from open-ended roles
 * (`GET …/roles`), so a role whose term-limited stand-in had expired (`LandRestricted`, ended 26.10) looked
 * ABSENT. The administrator added it again — and got "Internal error": the assignment row in
 * the database remained. The server now updates the existing row, and the form shows the expired role explicitly —
 * "LandRestricted — expired 26.10, re-assign?" — and lets it be restored with one click.
 *
 * ⚠ The same request (`['user-role-assignments', userId]`) as the scopes (`useUserRoleScopes`):
 * React Query does not send it a second time.
 */
export function DatedRoleNotices({
  userId,
  selected,
  label,
  onReassign,
  onChangeDates,
  today,
}: {
  userId: number | null;
  selected: readonly string[];
  /** Role name to display by code. */
  label: (code: string) => string;
  onReassign: (code: string) => void;
  /** ✎ P-1201-DEPUTY: return an active (or future) term-limited role to the form — change the term and scope. */
  onChangeDates?: ((row: UserRoleAssignmentView) => void) | undefined;
  /** Today as `yyyy-MM-dd` (for tests). */
  today?: string;
}): JSX.Element | null {
  const query = useQuery({
    queryKey: ['user-role-assignments', userId],
    // ⚠ The path is a literal: the `EndpointCoverageTests` guard looks for the consumer by text.
    queryFn: () => apiFetch<UserRoleAssignmentView[]>(`/api/v1/users/${userId ?? 0}/role-assignments`),
    enabled: userId !== null,
  });

  const dated = datedAssignments(query.data);
  if (dated.length === 0) return null;

  return (
    <Stack gap="xs" mt="xs" data-testid="dated-roles">
      {dated.map((row) => {
        const role = label(row.roleCode);
        const until = row.validTo ?? '';
        const localToday = today ?? todayOf(row);
        const date = formatDate(until);

        if (!isExpired(row, localToday)) {
          return (
            <Group key={row.roleCode} gap="xs" wrap="wrap" data-role-code={row.roleCode}>
              {row.validTo != null && (
                <Text size="sm" c="dimmed" data-role-validity="active">
                  {t('security.roleValidUntil', { role, date })}
                </Text>
              )}
              {row.validFrom != null && (row.validTo == null || row.validFrom.slice(0, 10) > localToday) && (
                <Text size="sm" c="dimmed" data-role-validity="from">
                  {t('security.roleValidFrom', { role, date: formatDate(row.validFrom) })}
                </Text>
              )}
              <ValidityZones zones={row.validityZones} />
              {onChangeDates !== undefined && !selected.includes(row.roleCode) && (
                <Button
                  size="xs"
                  variant="subtle"
                  aria-label={t('security.changeRoleDatesNamed', { role })}
                  onClick={() => onChangeDates(row)}
                >
                  {t('security.changeRoleDates')}
                </Button>
              )}
            </Group>
          );
        }

        const pending = selected.includes(row.roleCode);

        return (
          <Group key={row.roleCode} gap="xs" wrap="wrap" data-role-validity="expired" data-role-code={row.roleCode}>
            <Badge size="sm" color="statusWarning" variant="light">
              {t('security.roleExpiredOn', { date })}
            </Badge>
            <Text size="sm">
              {pending
                ? t('security.roleReassignPending', { role, date })
                : t('security.roleExpiredReassign', { role, date })}
            </Text>
            <ValidityZones zones={row.validityZones} />
            {!pending && (
              <Button
                size="xs"
                variant="light"
                aria-label={t('security.reassignRoleNamed', { role })}
                onClick={() => onReassign(row.roleCode)}
              >
                {t('security.reassignRole')}
              </Button>
            )}
          </Group>
        );
      })}
    </Stack>
  );
}

/** P-1201-LIMITS: the zone by whose local midnight the role dates apply (projects of the scope or of the site). */
export function ValidityZones({ zones }: { zones?: readonly string[] | undefined }): JSX.Element | null {
  if (zones === undefined || zones.length === 0) return null;

  return (
    <Text size="xs" c="dimmed" data-role-validity="zone">
      {t('security.roleValidityZone', { zone: zones.join(', ') })}
    </Text>
  );
}

/**
 * P-1201-LIMITS: "today" of the role's term — the local day of the zone named by the server (`validityZones`), not the browser's day.
 * Several zones — the earliest day: the role has expired only when it has expired everywhere. No zones or an unknown one — UTC, like the server.
 */
export function todayOf(row: Pick<UserRoleAssignmentView, 'validityZones'>, now: Date = new Date()): string {
  const days = (row.validityZones ?? []).map((zone) => dayIn(zone, now));
  return days.length === 0 ? utcTodayDateOnly(now) : days.reduce((min, day) => (day < min ? day : min));
}

function dayIn(zone: string, now: Date): string {
  try {
    // `en-CA` gives `yyyy-MM-dd`.
    return new Intl.DateTimeFormat('en-CA', { timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(now);
  } catch {
    return utcTodayDateOnly(now);
  }
}

/** The UTC day — for a role without a zone in the response. */
export function utcTodayDateOnly(now: Date = new Date()): string {
  return now.toISOString().slice(0, 10);
}

/** Term-limited personal assignments from the response (open-ended ones are shown by the form as chips). */
export function datedAssignments(data: unknown): UserRoleAssignmentView[] {
  if (!Array.isArray(data)) return [];

  return (data as UserRoleAssignmentView[]).filter(
    (row) =>
      typeof row === 'object' &&
      row !== null &&
      typeof row.roleCode === 'string' &&
      [row.validFrom, row.validTo].some((edge) => typeof edge === 'string' && edge.length > 0),
  );
}

/** Expired: the last day of validity (inclusive, like `RoleAssignment.IsEffectiveOn`) is earlier than today. */
export function isExpired(row: Pick<UserRoleAssignmentView, 'validTo'>, today: string): boolean {
  return typeof row.validTo === 'string' && row.validTo.slice(0, 10) < today;
}
