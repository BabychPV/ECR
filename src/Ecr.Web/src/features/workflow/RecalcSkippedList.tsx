import type { JSX } from 'react';
import { Alert, Anchor, List, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { sheetTabKey } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { monthParams } from '@/shared/documentMonth';

/** A sheet that recalculation skipped (approved): `02-contracts.md`, UAT-recalc-ux. */
export type SkippedSheet = components['schemas']['SkippedSheet'];

/** Response of `POST …/recalculate` (project or document): the job and skipped sheets. */
export interface RecalcRequestOutcome {
  readonly jobId?: string | null;
  readonly skipped?: readonly SkippedSheet[] | null;
  readonly skippedTruncated?: boolean;
  readonly nothingToRecalculate?: boolean;
}

/** Address of a document sheet in a period: the same form as on the document page (`?periodKey=&sheet=`). */
export function skippedSheetHref(
  sheet: Pick<SkippedSheet, 'documentId' | 'periodKey' | 'sheetCode'> & Partial<Pick<SkippedSheet, 'sheetCopyId'>>,
): string {
  // ✎ Debt 09.11: a sheet copy is its own tab (`code~id`, `sheetTabKey`).
  const query = new URLSearchParams({
    ...monthParams(sheet.periodKey),
    sheet: sheetTabKey(sheet.sheetCode, sheet.sheetCopyId ?? null),
  });
  return `/documents/${String(sheet.documentId)}?${query.toString()}`;
}

interface RecalcSkippedListProps {
  readonly outcome: RecalcRequestOutcome;
}

/**
 * ✎ UAT-recalc-ux (UAT 07.11: "Recalculate" refused with "Period … has submitted sheets", and the person could not find which
 * ones): after recalculation, "N approved sheets skipped" with an expanded list, each row a link to the
 * document, sheet and period. "Nothing to calculate" is not an error but the same list with an explanation.
 *
 * ⚠ The list is a native `<details>`: expansion from the keyboard (Enter/Space on `<summary>`) and state for the screen reader
 * without custom code.
 */
export function RecalcSkippedList({ outcome }: RecalcSkippedListProps): JSX.Element | null {
  const skipped = outcome.skipped ?? [];
  const nothing = outcome.nothingToRecalculate === true;

  if (skipped.length === 0 && !nothing) {
    return null;
  }

  const list =
    skipped.length === 0 ? null : (
      <details data-recalc-skipped="">
        <summary>
          <Text span size="sm">
            {t('recalc.skippedSummary', { count: String(skipped.length) })}
          </Text>
        </summary>
        <List size="sm" spacing="xs" mt="xs" listStyleType="none">
          {skipped.map((sheet) => {
            const documentName = localized(sheet.documentName ?? null);
            // ✎ Debt 09.11: the displayed name in the document ("Vessel 2" for a copy), otherwise the template name.
            const displayName = localized(sheet.sheetDisplayName ?? null);
            const sheetName = displayName.length > 0 ? displayName : localized(sheet.sheetName);
            const label = `${documentName.length > 0 ? documentName : sheet.documentCode} · ${
              sheetName.length > 0 ? sheetName : sheet.sheetCode
            } · ${String(sheet.periodKey)}`;

            return (
              <List.Item
                key={`${String(sheet.documentId)}-${String(sheet.sheetDefId)}-${String(sheet.sheetCopyId ?? 0)}-${String(sheet.periodKey)}`}
              >
                <Anchor component={Link} to={skippedSheetHref(sheet)} data-recalc-skipped-link="">
                  {label}
                </Anchor>
              </List.Item>
            );
          })}
        </List>
        {outcome.skippedTruncated === true && (
          <Text size="xs" c="dimmed" mt="xs">
            {t('recalc.skippedTruncated', { shown: String(skipped.length) })}
          </Text>
        )}
      </details>
    );

  return nothing ? (
    <Alert color="statusInfo" title={t('recalc.nothingToRecalculate')} data-recalc-nothing="">
      {list}
    </Alert>
  ) : (
    <Stack gap="xs">{list}</Stack>
  );
}
