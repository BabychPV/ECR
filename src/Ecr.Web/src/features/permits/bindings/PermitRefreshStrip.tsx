import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { useState, type JSX } from 'react';
import { Badge, Button, Group, Popover, Stack, Text, UnstyledButton, VisuallyHidden } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { DisabledReason } from '@/features/common/DisabledReason';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { invalidateSlices } from '@/features/grid/sliceCache';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { showApiError } from '@/shared/ui/notify';
import { refreshPermitBinding } from '../api/bindingsRuntimeApi';
import { RowsMode, refreshSummary, warningKind, type RefreshSummary } from './bindingModel';
import { warningText } from './bindingText';

export interface PermitRefreshStripProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Tables of the active sheet; the binding is carried by the `…/tables` response itself (`permitBinding`, PM-11b). */
  readonly tables: readonly DocumentTableDto[];
  /** The document is read-only (sheet state, closed period, lock, narrow screen). */
  readonly readOnly: boolean;
}

interface Outcome {
  readonly tableName: string;
  readonly summary: RefreshSummary;
}

/**
 * "From permit" + "Refresh from permit" above the document grid (Permits, PM-11).
 *
 * ⚠ No extra requests: whether a table is bound, the server says in `DocumentTableDto.permitBinding`
 * (code, mode, permit type) together with the table list the page already reads. So the strip is available to everyone who
 * sees the document, not only `Template.View`. Shown for mode `Rows` (in `Formulas` there are no rows).
 * ⚠ Rights: the action is disabled for a read-only document; whether rows can be added to exactly this table is decided by the
 * server (`403 ECR-ACCS-0403`) — the refusal is shown with a localized text.
 */
export function PermitRefreshStrip({ documentId, periodKey, tables, readOnly }: PermitRefreshStripProps): JSX.Element | null {
  const queryClient = useQueryClient();
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  const refresh = useMutation({
    mutationFn: ({ code }: { code: string; tableName: string; sheetDefId: number }) => refreshPermitBinding(documentId, code, periodKey),
    onSuccess: async (result, variables) => {
      setOutcome({ tableName: variables.tableName, summary: refreshSummary(result) });
      if (result.added + result.updated > 0) void refreshAfterDataChange(queryClient, documentId, { kind: 'input', periodKey });
      // Slices of exactly this sheet (CL-02), not the whole ['table-slice'] prefix: otherwise all mounted slices go.
      await Promise.all([
        invalidateSlices(queryClient, { documentId, periodKey, sheetDefId: variables.sheetDefId }),
        queryClient.invalidateQueries({ queryKey: ['document-tables', documentId] }),
      ]);
    },
    onError: (error: unknown) => {
      setOutcome(null);
      showApiError(error);
    },
  });

  const refreshLoading = usePendingLoading(refresh.isPending);

  const bound = tables.flatMap((table) =>
    table.permitBinding != null && table.permitBinding.mode === RowsMode
      ? [{ code: table.permitBinding.code, table, tableName: localized(table.tableNameL10n) || table.tableCode }]
      : [],
  );
  if (bound.length === 0) return null;

  // ✎ DOCUX L8 (no. 11): "from permit" — a CHIP in the status row, not a row per table above the grid: one table — the chip and
  // "Refresh from permit" next to it; several — a chip with a popup list (a row per table, its own button).
  const row = ({ code, table, tableName }: (typeof bound)[number]): JSX.Element => (
    <Group key={code} gap="xs" wrap="nowrap" align="center">
      <VisuallyHidden>{t('permits.sheetBinding.doc.tableLine', { name: tableName })}</VisuallyHidden>
      {bound.length > 1 && (
        <Text size="sm" style={{ flex: 1 }} aria-hidden="true">
          {tableName}
        </Text>
      )}
      {/* ⛔ U-6 (audit 2026-11): `DisabledReason` — the button is in focus, the reason in `aria-describedby`, the click is swallowed. */}
      <DisabledReason reason={readOnly ? t('permits.sheetBinding.doc.readOnly') : null}>
        <Button
          size="xs"
          variant="subtle"
          title={t('permits.sheetBinding.doc.tableLine', { name: tableName })}
          loading={refreshLoading && refresh.variables?.code === code}
          onClick={() => refresh.mutate({ code, tableName, sheetDefId: table.sheetDefId })}
        >
          {t('permits.sheetBinding.doc.refresh')}
        </Button>
      </DisabledReason>
    </Group>
  );
  const chip = (
    <Badge variant="light" data-testid="from-permit-badge">
      {bound.length > 1 ? `${t('permits.sheetBinding.doc.fromPermit')} (${String(bound.length)})` : t('permits.sheetBinding.doc.fromPermit')}
    </Badge>
  );

  return (
    <section aria-label={t('permits.sheetBinding.doc.region')} data-testid="permit-refresh-strip" className="ecr-permit-chip">
      {bound.length === 1 ? (
        <Group gap="xs" wrap="nowrap" align="center">
          {chip}
          {bound.map(row)}
        </Group>
      ) : (
        <Popover position="bottom-start" withArrow shadow="md" width={360}>
          <Popover.Target>
            <UnstyledButton aria-label={t('permits.sheetBinding.doc.region')} data-testid="from-permit-menu">
              {chip}
            </UnstyledButton>
          </Popover.Target>
          <Popover.Dropdown>
            <Stack gap="xs">{bound.map(row)}</Stack>
          </Popover.Dropdown>
        </Popover>
      )}

      {outcome === null ? null : (
        // ✎ DOCUX L7 (priority 8): the refresh summary — in the notice row; details — in Status.
        <NoticeSlot
          id="permit-refresh-result"
          priority={8}
          tone={outcome.summary.warnings.length > 0 || outcome.summary.keptKeys.length > 0 ? 'warning' : 'info'}
          text={
            outcome.summary.unchanged
              ? t('permits.sheetBinding.doc.unchanged', { name: outcome.tableName })
              : t('permits.sheetBinding.doc.result', { name: outcome.tableName, added: outcome.summary.added, updated: outcome.summary.updated })
          }
          onDismiss={() => setOutcome(null)}
          testId="notice-permit-refresh"
        >
        <Banner
          tone={outcome.summary.warnings.length > 0 || outcome.summary.keptKeys.length > 0 ? 'warning' : 'success'}
          testId="permit-refresh-result"
          dismiss={{ label: t('permits.sheetBinding.doc.dismiss'), onDismiss: () => setOutcome(null) }}
          text={
            <>
              <Text size="sm">
                {outcome.summary.unchanged
                  ? t('permits.sheetBinding.doc.unchanged', { name: outcome.tableName })
                  : t('permits.sheetBinding.doc.result', {
                      name: outcome.tableName,
                      added: outcome.summary.added,
                      updated: outcome.summary.updated,
                    })}
              </Text>
              {outcome.summary.keptKeys.length > 0 ? (
                <Text size="sm">{t('permits.sheetBinding.doc.kept', { count: outcome.summary.keptKeys.length, keys: outcome.summary.keptKeys.join(', ') })}</Text>
              ) : null}
              {outcome.summary.warnings.map((warning) => (
                <Text size="sm" key={`${warning.code}:${warning.text}`}>
                  {warningText(warningKind(warning), warning.args)}
                </Text>
              ))}
            </>
          }
        />
        </NoticeSlot>
      )}
    </section>
  );
}
