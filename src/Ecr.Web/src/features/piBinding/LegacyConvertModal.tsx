import { useState, type JSX } from 'react';
import { Alert, Badge, Button, Checkbox, Group, SegmentedControl, Skeleton, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { FormModal } from '@/shared/ui/FormModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { convertLegacyMaps, type LegacyMapConversionRow } from './bindingApi';
import { cellBindingKeys } from './bindingQueries';
import { legacyRefusalText, legacyRequestOf, pickedIds, type LegacyScope } from './legacyConversionModel';

export interface LegacyConvertModalProps {
  /** Межі переводу (сутність джерела або таблиця шаблону). */
  readonly scope: LegacyScope;
  /** Ширші межі на вибір (з таблиці — уся версія шаблону); `null` — без перемикача. */
  readonly wider?: LegacyScope | null | undefined;
  readonly opened: boolean;
  readonly onClose: () => void;
  /** Мапінги переведено (сторінка перечитує свої дані). */
  readonly onDone?: (() => void) | undefined;
}

/**
 * ✎ D-603 крок 10: діалог «Перевести на прив'язку» — пробний запуск одразу після відкриття (`dryRun`), таблиця з
 * підсумком кожного мапінгу (тег, таблиця й колонка, рядок, згортка, скільки ручних значень лишиться, відмова з текстом
 * сервера), позначки «переводити» на мапінгах, що проходять, і одна дія «Перевести (N)».
 *
 * ⚠ Лінивий чанк (`useLegacyConvertModal`): ні сторінка сутності, ні вкладка «PI» конструктора не несуть цього коду, доки
 * діалог не відкрили.
 */
export function LegacyConvertModal({ scope, wider = null, opened, onClose, onDone }: LegacyConvertModalProps): JSX.Element {
  const queryClient = useQueryClient();
  const [useWider, setUseWider] = useState(false);
  const [excluded, setExcluded] = useState<ReadonlySet<number>>(new Set());
  const active = useWider && wider !== null ? wider : scope;

  const trial = useQuery({
    queryKey: cellBindingKeys.legacy(active),
    queryFn: () => convertLegacyMaps(legacyRequestOf(active, true, null)),
    enabled: opened,
    // Пробний запуск — знімок стану бази на мить відкриття: кожне відкриття питає заново.
    gcTime: 0,
    staleTime: 0,
  });

  const rows = trial.data?.rows ?? [];
  const picked = pickedIds(rows, excluded);

  const apply = useMutation({
    mutationFn: () => convertLegacyMaps(legacyRequestOf(active, false, picked)),
    onSuccess: (result) => {
      showDone(t('piBinding.legacy.done', { converted: result.converted, kept: result.manualCellsKept }));
      // Прив'язки таблиць — перечитати; пробний запуск цього діалогу — ні (діалог закривається).
      void queryClient.invalidateQueries({
        queryKey: cellBindingKeys.all,
        predicate: (query) => query.queryKey[1] !== 'convert-legacy',
      });
      onDone?.();
      onClose();
    },
    onError: (error) => {
      showApiError(error);
      // Між пробним запуском і записом стан міг змінитися — показати актуальний.
      void trial.refetch();
    },
  });
  const applyLoading = usePendingLoading(apply.isPending);

  const toggle = (id: number, on: boolean): void =>
    setExcluded((prev) => {
      const next = new Set(prev);
      if (on) next.delete(id);
      else next.add(id);
      return next;
    });

  const manual = rows.filter((r) => r.ok && !excluded.has(r.fieldMapId)).reduce((sum, r) => sum + r.manualCells, 0);

  return (
    <FormModal opened={opened} onClose={onClose} title={t('piBinding.legacy.title')} size="xl" guard={false}>
      <Stack gap="sm" data-testid="legacy-convert-modal">
        <Text size="sm">{t('piBinding.legacy.hint')}</Text>

        {wider !== null && (
          <SegmentedControl
            size="xs"
            value={useWider ? 'wider' : 'own'}
            onChange={(value) => {
              setUseWider(value === 'wider');
              setExcluded(new Set());
            }}
            data={[
              { value: 'own', label: t('piBinding.legacy.scopeTable') },
              { value: 'wider', label: t('piBinding.legacy.scopeVersion') },
            ]}
            data-testid="legacy-convert-scope"
          />
        )}

        {trial.isError ? (
          <ErrorAlert error={trial.error} onRetry={() => void trial.refetch()} />
        ) : trial.data === undefined ? (
          <Skeleton height={120} radius="sm" />
        ) : rows.length === 0 ? (
          <Alert color="statusInfo" role="status" data-testid="legacy-convert-empty">
            {t('piBinding.legacy.empty')}
          </Alert>
        ) : (
          <>
            <Text size="sm" data-testid="legacy-convert-summary">
              {t('piBinding.legacy.summary', { convertible: picked.length, total: rows.length, manual })}
            </Text>
            <Table striped withTableBorder data-testid="legacy-convert-rows">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th w={36} />
                  <Table.Th>{t('piBinding.col.tag')}</Table.Th>
                  <Table.Th>{t('piBinding.legacy.col.table')}</Table.Th>
                  <Table.Th>{t('piBinding.col.column')}</Table.Th>
                  <Table.Th>{t('piBinding.col.row')}</Table.Th>
                  <Table.Th>{t('piBinding.aggregation')}</Table.Th>
                  <Table.Th>{t('piBinding.legacy.col.manual')}</Table.Th>
                  <Table.Th>{t('piBinding.col.status')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {rows.map((row) => (
                  <LegacyRow
                    key={row.fieldMapId}
                    row={row}
                    picked={row.ok && !excluded.has(row.fieldMapId)}
                    onToggle={(on) => toggle(row.fieldMapId, on)}
                  />
                ))}
              </Table.Tbody>
            </Table>
          </>
        )}

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            onClick={() => apply.mutate()}
            loading={applyLoading}
            disabled={picked.length === 0 || trial.isFetching}
            data-testid="legacy-convert-apply"
          >
            {t('piBinding.legacy.apply', { count: picked.length })}
          </Button>
        </Group>
      </Stack>
    </FormModal>
  );
}

function LegacyRow({
  row,
  picked,
  onToggle,
}: {
  readonly row: LegacyMapConversionRow;
  readonly picked: boolean;
  readonly onToggle: (on: boolean) => void;
}): JSX.Element {
  return (
    <Table.Tr data-field-map={row.fieldMapId} data-ok={row.ok ? 'true' : 'false'}>
      <Table.Td>
        {row.ok && (
          <Checkbox
            checked={picked}
            onChange={(event) => onToggle(event.currentTarget.checked)}
            aria-label={t('piBinding.legacy.pick')}
          />
        )}
      </Table.Td>
      <Table.Td ff="monospace">
        {row.sourceField}
        {!row.fieldMapIsActive && (
          <Badge ml="xs" size="xs" variant="light" color="statusWarning">
            {t('piBinding.legacy.paused')}
          </Badge>
        )}
      </Table.Td>
      <Table.Td ff="monospace">{row.tableCode}</Table.Td>
      <Table.Td ff="monospace">{row.columnCode}</Table.Td>
      <Table.Td ff="monospace">{row.rowKey}</Table.Td>
      <Table.Td>{row.aggregation ?? '—'}</Table.Td>
      <Table.Td>{row.ok ? row.manualCells : '—'}</Table.Td>
      <Table.Td>
        {row.ok ? (
          <Badge color="statusSuccess" variant="light">
            {t('piBinding.legacy.ok')}
          </Badge>
        ) : (
          <Text size="sm" c="statusError">
            {legacyRefusalText(row)}
          </Text>
        )}
      </Table.Td>
    </Table.Tr>
  );
}
