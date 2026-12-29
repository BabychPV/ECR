import { useContext, useId, useState, type JSX } from 'react';
import { Badge, Button, Popover, Stack, Text } from '@mantine/core';
import { DocumentPeriodContext } from '@/features/documents/documentPeriod';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { untilTextInZone } from '@/shared/siteMoment';
import { reopenedRanges, type ReopenedMonth } from './reopenedRanges';

export interface ReopenedMonthsChipProps {
  /** Active exceptions «month reopened for the document» (`reopenedPeriods` of the card, ascending). */
  readonly periods: readonly ReopenedMonth[];
  readonly timeZoneId?: string | null | undefined;
}

/**
 * ✎ b14 doc-notices-compact (human 25.11, doc 96 after reopening Jan–Sep): instead of a banner-list of 9 rows above
 * the grid — ONE chip in the header: «Reopened: Jan–Sep 2026 · until Nov 25, 11:59 PM». Adjacent months with the same deadline —
 * a range, different deadlines — several ranges separated by «;».
 *
 * ✎ D-584 (AC-2, human 28.11: under the chip again 9 identical rows «<month> is reopened … until Nov 28, 11:59 PM»):
 * the hint no longer lists the months. A click — a short explanation: ONE row per range; the per-month list — only
 * behind «Show each month (N)». The description for the reader — the same range rows.
 *
 * ⚠ The height is the badge height (does not shift the grid). An empty list — no chip.
 */
export function ReopenedMonthsChip({ periods, timeZoneId }: ReopenedMonthsChipProps): JSX.Element | null {
  const summaryId = useId();
  const [months, setMonths] = useState(false);
  const kind = useContext(DocumentPeriodContext)?.kind;
  if (periods.length === 0) return null;

  const until = (openUntil: string): string => untilTextInZone(openUntil, timeZoneId);
  const ranges = reopenedRanges(periods, until, kind);
  const rangeTexts = ranges.map((range) => t('document.notices.reopenedRange', { months: range.months, until: range.until }));
  const label = t('document.notices.reopened', { ranges: rangeTexts.join('; ') });
  const lines = [...periods]
    .sort((a, b) => a.periodKey - b.periodKey)
    .map((period) => ({ key: period.periodKey, text: t('document.reopen.done', { period: formatPeriodKey(period.periodKey, kind), until: until(period.openUntil) }) }));
  const look = badgeLook('info');

  return (
    <>
    <Popover position="bottom-start" withArrow shadow="md" width={360} onClose={() => setMonths(false)}>
      <Popover.Target>
        <Badge
          component="button"
          type="button"
          size="sm"
          variant="transparent"
          radius="xs"
          c={look.text}
          bg={look.bg}
          styles={{
            root: {
              height: 22,
              border: `1px solid ${look.border}`,
              textTransform: 'none',
              letterSpacing: 'normal',
              fontWeight: 500,
              cursor: 'pointer',
              maxWidth: 460,
            },
            label: { overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' },
          }}
          aria-describedby={summaryId}
          data-testid="document-reopened-chip"
          data-reopened-ranges={ranges.length}
        >
          {label}
        </Badge>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap="xs" data-testid="document-reopened-summary">
          {rangeTexts.map((text) => (
            <Text key={text} size="sm" data-reopened-range="">
              {text}
            </Text>
          ))}
          {periods.length > 1 && (
            <Button
              size="xs"
              variant="subtle"
              style={{ alignSelf: 'flex-start' }}
              aria-expanded={months}
              onClick={() => setMonths((value) => !value)}
              data-testid="document-reopened-months-toggle"
            >
              {months ? `▴ ${t('document.notices.reopenedHideMonths')}` : `▾ ${t('document.notices.reopenedShowMonths', { count: periods.length })}`}
            </Button>
          )}
          {months && (
            <Stack gap="xs" component="ul" m="0" pl="md" data-testid="document-reopened-months">
              {lines.map((line) => (
                <li key={line.key}>
                  <Text size="xs">{line.text}</Text>
                </li>
              ))}
            </Stack>
          )}
        </Stack>
      </Popover.Dropdown>
    </Popover>
      {/* Chip description for the reader — the range rows (not a per-month list). */}
      <span id={summaryId} hidden>
        {rangeTexts.join('; ')}
      </span>
    </>
  );
}
