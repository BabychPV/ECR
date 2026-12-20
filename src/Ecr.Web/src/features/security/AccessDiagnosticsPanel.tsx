import type { JSX } from 'react';
import { Alert, Badge, Code, Group, Stack, Table, Text, Title } from '@mantine/core';
import type { AccessDiagnosticsView } from '@/api/types';
import { t } from '@/shared/i18n';

/** How many group role codes to show in a row; more — as a number (the full list is in "Effective roles"). */
const MaxInlineRoles = 3;

/**
 * Where a person's roles came from (or did not come from) (`H-21`).
 *
 * ⛔ The panel exists against **silence**. Roles of domain users are assigned to
 * an AD group (`ФВ-6.15`), the membership comes from the sign-in ticket (`ФВ-6.15a`), and
 * while the environment is without a domain — most will get zero roles. It looks
 * exactly like a healthy system without data: the person signs in, sees empty
 * lists and thinks there are simply no documents.
 *
 * ⚠ **All** SIDs from the ticket are shown, not only the matches. A list of only
 * matches would be empty for a person without rights — the same silence, just on
 * a separate screen. A SID that gave nothing is exactly what one takes to the AD department.
 */
export function AccessDiagnosticsPanel({
  view,
}: {
  view: AccessDiagnosticsView;
}): JSX.Element {
  return (
    <Stack gap="md">
      <Group gap="xs" wrap="wrap">
        <Text fw={600}>{view.userName}</Text>
        <Badge variant="light">{view.provider}</Badge>

        {/* ⚠ One's own SID is not a secret and at the same time the only thing by which a person is recognized
            catalog: without it an appeal to the AD department has to start with
            "who are you". */}
        {view.principalSid !== null && <Code>{view.principalSid}</Code>}
      </Group>

      {/*
       * ⛔ The most important row of the panel. For SOMEONE ELSE's record the group list is empty
       * always — we do not have the other session's ticket (`P-02`) — and without this
       * explanation the emptiness would read as "the person is in no
       * groups". That is untrue, and with exactly such an untruth the screen against silence
       * would produce its own.
       */}
      {!view.groupsFromTicket && (
        <Alert color="statusWarning" title={t('myGroups.notMineTitle')}>
          {t('myGroups.notMineHint')}
        </Alert>
      )}

      {view.groupsFromTicket && view.groups.length === 0 && (
        <Alert color="statusWarning" title={t('myGroups.noSidsTitle')}>
          {t('myGroups.noSidsHint')}
        </Alert>
      )}

      {view.groupsFromTicket && view.groups.length > 0 && view.unmatchedSids.length > 0 && (
        <Alert
          color="statusWarning"
          title={t('myGroups.unmatchedTitle', { count: view.unmatchedSids.length })}
        >
          {t('myGroups.unmatchedHint')}
        </Alert>
      )}

      {view.groups.length > 0 && (
        <Stack gap="xs">
          <Title order={5}>{t('myGroups.ticketGroups')}</Title>
          <Table.ScrollContainer minWidth={480}>
            <Table striped highlightOnHover>
              <Table.Caption>{t('myGroups.ticketGroupsHint')}</Table.Caption>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('myGroups.sid')}</Table.Th>
                  <Table.Th>{t('myGroups.matched')}</Table.Th>
                  <Table.Th>{t('security.roles')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {view.groups.map((group) => (
                  <Table.Tr key={group.sid}>
                    <Table.Td>
                      <Code>{group.sid}</Code>
                    </Table.Td>
                    <Table.Td>
                      {/* ⚠ A word, not a colour: "matched" and "no" must
                          читатися тим, хто не бачить кольору (`ФВ-14.16`). */}
                      {/* ⛔ Q-272: a bare `color="green"` — the same defect
                          class T7-02/T7-03 (Q-262), left outside the boundary of that
                          card. `variant="light"` on a theme with `primaryShade:
                          { light: 6, dark: 5 }` takes text/background from the default
                          Mantine `green` scale (index 6), not from the tuned one
                          — and gave 2.175:1 in the light theme (below AA
                          text=4.5:1); `gray` is neutral, not a status, so it is not
                          touched. */}
                      <Badge color={group.matched ? 'statusSuccess' : 'gray'} variant="light">
                        {group.matched ? t('myGroups.yes') : t('myGroups.no')}
                      </Badge>
                    </Table.Td>
                    <Table.Td>
                      {/* LOW: 20 role codes are not repeated here and in "Effective roles" below — a long list only as a number. */}
                      {group.roleCodes.length === 0
                        ? '—'
                        : group.roleCodes.length > MaxInlineRoles
                          ? t('myGroups.rolesCount', { count: group.roleCodes.length })
                          : group.roleCodes.join(', ')}
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        </Stack>
      )}

      <Stack gap="xs">
        <Title order={5}>{t('myGroups.effective')}</Title>
        <Text size="sm">
          {view.effectiveRoleCodes.length === 0
            ? t('myGroups.noRoles')
            : view.effectiveRoleCodes.join(', ')}
        </Text>

        {view.personalRoleCodes.length > 0 && (
          <Text size="sm" c="dimmed">
            {t('myGroups.personal', { roles: view.personalRoleCodes.join(', ') })}
          </Text>
        )}

        {/* ⛔ "The role was there, the substitution ended" and "the role was never there" — different
            responses: the first is cured by extending the assignment, the second —
            by creating a new one. */}
        {view.expiredRoleCodes.length > 0 && (
          <Text size="sm" c="statusWarning">
            {t('myGroups.expired', { roles: view.expiredRoleCodes.join(', ') })}
          </Text>
        )}
      </Stack>

      {view.groupAssignmentsInSystem.length > 0 && (
        <Stack gap="xs">
          <Title order={5}>{t('myGroups.catalogue')}</Title>
          <Table.ScrollContainer minWidth={480}>
            <Table striped>
              <Table.Caption>{t('myGroups.catalogueHint')}</Table.Caption>
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('myGroups.sid')}</Table.Th>
                  <Table.Th>{t('security.roles')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {view.groupAssignmentsInSystem.map((assignment) => (
                  <Table.Tr key={assignment.sid}>
                    <Table.Td>
                      <Code>{assignment.sid}</Code>
                    </Table.Td>
                    <Table.Td>{assignment.roleCodes.join(', ')}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        </Stack>
      )}
    </Stack>
  );
}
