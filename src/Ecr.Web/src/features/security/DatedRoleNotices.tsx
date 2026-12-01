import type { JSX } from 'react';
import { Badge, Button, Group, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { UserRoleAssignmentView } from '@/api/types';
import { formatDate } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';

/**
 * Строкові призначення ролей у формі доступу — передусім ті, що СПЛИЛИ.
 *
 * ⛔ P1 (людина 08.11, кореляція e16184de): форма будувалась лише з безстрокових ролей
 * (`GET …/roles`), тож роль, чия строкова підміна сплила (`LandRestricted`, кінець 26.10), виглядала
 * ВІДСУТНЬОЮ. Адміністратор додавав її знову — і отримував «Internal error»: рядок призначення в
 * базі лишався. Сервер тепер оновлює наявний рядок, а форма показує сплилу роль явно —
 * «LandRestricted — expired 26.10, re-assign?» — і дає повернути її одним натиском.
 *
 * ⚠ Той самий запит (`['user-role-assignments', userId]`), що й області (`useUserRoleScopes`):
 * React Query не шле його вдруге.
 */
export function DatedRoleNotices({
  userId,
  selected,
  label,
  onReassign,
  onChangeDates,
  today = utcTodayDateOnly(),
}: {
  userId: number | null;
  selected: readonly string[];
  /** Назва ролі для показу за кодом. */
  label: (code: string) => string;
  onReassign: (code: string) => void;
  /** ✎ P-1201-DEPUTY: повернути чинну (чи майбутню) строкову роль у форму — змінити строк і область. */
  onChangeDates?: ((row: UserRoleAssignmentView) => void) | undefined;
  /** Сьогодні `yyyy-MM-dd` (для тестів). */
  today?: string;
}): JSX.Element | null {
  const query = useQuery({
    queryKey: ['user-role-assignments', userId],
    // ⚠ Шлях літералом: сторож `EndpointCoverageTests` шукає споживача за текстом.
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
        const date = formatDate(until);

        if (!isExpired(row, today)) {
          return (
            <Group key={row.roleCode} gap="xs" wrap="wrap" data-role-code={row.roleCode}>
              {row.validTo != null && (
                <Text size="sm" c="dimmed" data-role-validity="active">
                  {t('security.roleValidUntil', { role, date })}
                </Text>
              )}
              {row.validFrom != null && (row.validTo == null || row.validFrom.slice(0, 10) > today) && (
                <Text size="sm" c="dimmed" data-role-validity="from">
                  {t('security.roleValidFrom', { role, date: formatDate(row.validFrom) })}
                </Text>
              )}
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

/**
 * ✎ b25a: «сьогодні» для строку ролі — UTC, як на сервері (`RoleAssignment.IsEffectiveOn` рахує за `clock.UtcNow`);
 * локальний день людини біля півночі показав би роль сплилою (чи чинною) не тоді, коли її вважає сервер.
 */
export function utcTodayDateOnly(now: Date = new Date()): string {
  return now.toISOString().slice(0, 10);
}

/** Строкові особисті призначення з відповіді (безстрокові форма показує чіпами). */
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

/** Сплило: останній день дії (включно, як `RoleAssignment.IsEffectiveOn`) — раніше за сьогодні. */
export function isExpired(row: Pick<UserRoleAssignmentView, 'validTo'>, today: string): boolean {
  return typeof row.validTo === 'string' && row.validTo.slice(0, 10) < today;
}
