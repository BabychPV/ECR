import { useId, useState, type JSX } from 'react';
import { Badge, Button, Popover, Stack, Text } from '@mantine/core';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { untilTextInZone } from '@/shared/siteMoment';
import { reopenedRanges, type ReopenedMonth } from './reopenedRanges';

export interface ReopenedMonthsChipProps {
  /** Діючі винятки «місяць відкрито для документа» (`reopenedPeriods` картки, за зростанням). */
  readonly periods: readonly ReopenedMonth[];
  readonly timeZoneId?: string | null | undefined;
}

/**
 * ✎ b14 doc-notices-compact (людина 25.11, doc 96 після перевідкриття січ–вер): замість банера-списку з 9 рядків над
 * сіткою — ОДИН чип у шапці: «Reopened: Jan–Sep 2026 · until Nov 25, 11:59 PM». Суміжні місяці з однаковим строком —
 * діапазон, різні строки — кілька діапазонів через «;».
 *
 * ✎ D-584 (AC-2, людина 28.11: під чипом знову 9 однакових рядків «<місяць> is reopened … until Nov 28, 11:59 PM»):
 * підказка більше не перелічує місяці. Клік — коротке пояснення: ОДИН рядок на діапазон; по-місячний перелік — лише
 * за «Show each month (N)». Опис для читалки — ті самі рядки діапазонів.
 *
 * ⚠ Висота — висота бейджа (не зсуває сітку). Порожній перелік — чипа немає.
 */
export function ReopenedMonthsChip({ periods, timeZoneId }: ReopenedMonthsChipProps): JSX.Element | null {
  const summaryId = useId();
  const [months, setMonths] = useState(false);
  if (periods.length === 0) return null;

  const until = (openUntil: string): string => untilTextInZone(openUntil, timeZoneId);
  const ranges = reopenedRanges(periods, until);
  const rangeTexts = ranges.map((range) => t('document.notices.reopenedRange', { months: range.months, until: range.until }));
  const label = t('document.notices.reopened', { ranges: rangeTexts.join('; ') });
  const lines = [...periods]
    .sort((a, b) => a.periodKey - b.periodKey)
    .map((period) => ({ key: period.periodKey, text: t('document.reopen.done', { period: formatPeriodKey(period.periodKey), until: until(period.openUntil) }) }));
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
      {/* Опис чипа для читалки — рядки діапазонів (не по-місячний перелік). */}
      <span id={summaryId} hidden>
        {rangeTexts.join('; ')}
      </span>
    </>
  );
}
