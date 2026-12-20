import { useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Modal, Table, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { AccessMatrixCellDto, AccessMatrixDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Hint } from '@/shared/ui/Hint';
import { t } from '@/shared/i18n';

/**
 * The preview of the access matrix `period × sheet` (`ФВ-2.18`).
 *
 * ⛔ The point of the screen is to see a mistake in the rules **before publication**. After it the
 * structure is frozen, and the only way to fix a rule is to clone the version
 * and move the projects to it. So the matrix shows not "as intended" but what
 * the server will return: both sides are computed by the same calculator.
 *
 * ⚠ Two kinds of rules depend on document data that the template does not have yet
 * (`SourceWindow`, `Expression`). Such a sheet is marked directly — a silent
 * "available" in place of a future lock is worse than no preview.
 */
export function AccessMatrix({
  templateVersionId,
  opened: controlledOpened,
  onClose,
}: {
  templateVersionId: number;
  /**
   * ✎ b4b (mockup `screens-templates.js`, KIT §1.2): in the constructor header the matrix is
   * a "More" menu item, not a separate button. `opened` is set — there is no own button,
   * the dialog is opened by the caller; without it the behaviour is the same as it was.
   */
  opened?: boolean;
  onClose?: () => void;
}): JSX.Element {
  const [ownOpened, setOwnOpened] = useState(false);
  const controlled = controlledOpened !== undefined;
  const opened = controlled ? controlledOpened : ownOpened;
  const setOpened = (next: boolean): void => {
    if (controlled) {
      if (!next) onClose?.();
    } else setOwnOpened(next);
  };

  const matrix = useQuery({
    queryKey: queryKeys.templates.accessMatrix(templateVersionId),
    queryFn: () =>
      apiFetch<AccessMatrixDto>(`/api/v1/template-versions/${templateVersionId}/access-matrix`),
    enabled: opened,
  });

  return (
    <>
      {!controlled && (
        <Button variant="default" onClick={() => setOpened(true)}>
          {t('version.accessMatrix')}
        </Button>
      )}

      <Modal
        opened={opened}
        onClose={() => setOpened(false)}
        title={t('version.accessMatrix')}
        size="xl"
      >
        <AsyncBoundary<AccessMatrixDto>
          isPending={matrix.isPending}
          error={matrix.error}
          data={matrix.data}
          isEmpty={(result) => result.sheets.length === 0}
          emptyTitle={t('version.empty')}
          emptyHint={t('version.emptyHint')}
          onRetry={() => void matrix.refetch()}
        >
          {(result) => (
            <>
              <Alert mt="md" color="gray" title={t('version.accessMatrixHint')}>
                {t('version.accessMatrixLegend')}
              </Alert>

              <Table striped withTableBorder mt="md" className="ecr-sticky-head">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('version.accessMatrixSheet')}</Table.Th>
                    {Array.from({ length: result.periodCount }, (_, index) => (
                      <Table.Th key={index + 1} style={{ textAlign: 'center' }}>
                        {index + 1}
                      </Table.Th>
                    ))}
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {result.sheets.map((sheet) => (
                    <Table.Tr key={sheet.sheetDefId}>
                      <Table.Td>
                        {localized(sheet.nameL10n) || sheet.code}{' '}
                        <Text span c="dimmed" size="xs">
                          ({sheet.code})
                        </Text>
                        {/* ⛔ The mark is on the SHEET, not on the cell:
                            the rule depends on the data in each period
                            equally, and twelve identical icons would read
                            as twelve different caveats.
                            ⚠ `Hint` with `focusable`: the badge is not in the
                            tab order, and under a `Tooltip` the caveat was seen
                            only by the mouse. */}
                        {sheet.dependsOnData && (
                          <Hint label={t('version.accessMatrixDataHint')} focusable>
                            <Badge ml="xs" size="xs" variant="outline" color="statusWarning">
                              {t('version.accessMatrixData')}
                            </Badge>
                          </Hint>
                        )}
                      </Table.Td>
                      {sheet.cells.map((cell) => (
                        <Table.Td key={cell.periodSequence} style={{ textAlign: 'center' }}>
                          <Cell cell={cell} />
                        </Table.Td>
                      ))}
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </>
          )}
        </AsyncBoundary>

        <Group justify="flex-end" mt="md">
          {/* ⛔ X-18: a read-only dialog — there is nothing to cancel, so "Close". */}
          <Button variant="default" onClick={() => setOpened(false)}>
            {t('common.close')}
          </Button>
        </Group>
      </Modal>
    </>
  );
}

/**
 * One matrix cell.
 *
 * ⛔ The state carries a **sign**, not only a colour (`ФВ-14.18`): about 8% of men
 * do not distinguish some colours, and a matrix of twelve columns is exactly the
 * place where the eye looks for a difference quickly and makes mistakes.
 *
 * ⚠ The sign is `role="img"` with a state name: `aria-label` on a bare `<span>`
 * (role `generic`) is ignored by readers. The reason (`detail`) — via a `Hint` with
 * focus, because under a `Tooltip` only the mouse saw it. A cell without a reason
 * does NOT get a tab stop: the state name is already in `aria-label`, the legend is
 * above the table, and two hundred identical stops in a `sheet × 12` matrix would make
 * it impassable from the keyboard.
 */
function Cell({ cell }: { cell: AccessMatrixCellDto }): JSX.Element {
  const label =
    cell.state === 'Editable'
      ? t('version.accessEditable')
      : cell.state === 'Partial'
        ? t('version.accessPartial')
        : t('version.accessBlocked');

  const sign = cell.state === 'Editable' ? '·' : cell.state === 'Partial' ? '◑' : '✕';

  const mark = (
    <Text
      span
      role="img"
      aria-label={label}
      c={
        cell.state === 'Editable' ? 'dimmed' : cell.state === 'Partial' ? 'statusWarning' : 'statusError'
      }
      fw={cell.state === 'Editable' ? 400 : 700}
    >
      {sign}
    </Text>
  );

  if (cell.detail === null || cell.detail === '') return mark;

  return (
    <Hint label={cell.detail} focusable>
      {mark}
    </Hint>
  );
}
