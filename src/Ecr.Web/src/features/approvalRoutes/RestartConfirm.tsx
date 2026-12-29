import type { JSX } from 'react';
import { List, Text } from '@mantine/core';
import { useProjectPeriodName, type ProjectPeriodName } from '@/features/projects/projectPeriodName';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { localized } from '@/shared/i18n/localized';
import type { ApprovalRouteImpactDto } from './approvalRoutesApi';

type RestartedSheet = ApprovalRouteImpactDto['sheets'][number];

/** First non-empty name: interface language → code → identifier. */
function firstOf(name: string, code: string | null | undefined, id: number): string {
  if (name.length > 0) return name;
  if (code !== null && code !== undefined && code.length > 0) return code;
  return String(id);
}

/**
 * ✎ B155-names: substitutions for the list row — project, document and sheet names ("<Name> N" for copies, as in the
 * document tab) from the server; no name — the code, no code — the identifier.
 */
function restartSheetParams(sheet: RestartedSheet, periodName: ProjectPeriodName): Record<string, string> {
  const display = localized(sheet.sheetDisplayName ?? null);

  return {
    project: firstOf(localized(sheet.projectName ?? null), sheet.projectCode, sheet.projectId),
    document: firstOf(localized(sheet.documentName ?? null), sheet.documentCode, sheet.documentId),
    sheet: firstOf(display.length > 0 ? display : localized(sheet.sheetName ?? null), sheet.sheetCode, sheet.sheetDefId),
    period: periodName(sheet.periodKey, sheet),
  };
}

/**
 * ✎ B155 (variant C): confirmation "N submitted sheets will restart approval from the first step".
 *
 * ⚠ `total` — all such sheets, `visible` — only in projects the caller can see, `sheets` — the visible ones (at most 200,
 * `truncated`). The difference `total − visible` is named separately: otherwise a person who sees two sheets would confirm
 * the restart of twenty.
 */
export function RestartConfirm({
  impact,
  isPending,
  onConfirm,
  onClose,
}: {
  readonly impact: ApprovalRouteImpactDto | null;
  readonly isPending: boolean;
  readonly onConfirm: () => void;
  readonly onClose: () => void;
}): JSX.Element {
  const total = impact?.total ?? 0;
  const visible = impact?.visible ?? 0;
  const hidden = Math.max(0, total - visible);
  const sheets = impact?.sheets ?? [];
  const periodName = useProjectPeriodName(sheets.length > 0);

  const consequences = [
    t('approvalRoutes.restartVisible', { visible, total }),
    ...(hidden > 0 ? [t('approvalRoutes.restartHidden', { hidden })] : []),
    ...(impact?.truncated === true ? [{ text: t('approvalRoutes.restartTruncated', { count: sheets.length }), note: true }] : []),
  ];

  return (
    <ConfirmModal
      opened={impact !== null}
      title={t('approvalRoutes.restartTitle', { total })}
      text={t('approvalRoutes.restartText')}
      consequences={consequences}
      verb={t('approvalRoutes.restartVerb')}
      isPending={isPending}
      onConfirm={onConfirm}
      onClose={onClose}
    >
      {sheets.length > 0 ? (
        <List size="sm" spacing="xs" data-testid="approval-route-restart-sheets" aria-label={t('approvalRoutes.restartListLabel')}>
          {sheets.map((sheet) => (
            <List.Item key={`${String(sheet.documentId)}:${String(sheet.sheetDefId)}:${String(sheet.sheetCopyId ?? 0)}:${String(sheet.periodKey)}`}>
              <Text size="sm">
                {sheet.sheetCopyId === null
                  ? t('approvalRoutes.restartSheetLine', restartSheetParams(sheet, periodName))
                  : t('approvalRoutes.restartSheetCopyLine', restartSheetParams(sheet, periodName))}
              </Text>
            </List.Item>
          ))}
        </List>
      ) : null}
    </ConfirmModal>
  );
}
