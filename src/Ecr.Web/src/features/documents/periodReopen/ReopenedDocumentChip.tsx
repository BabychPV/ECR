import { useId, type JSX } from 'react';
import { Badge, Popover, Text, VisuallyHidden } from '@mantine/core';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { t } from '@/shared/i18n';
import { untilTextInZone } from '@/shared/siteMoment';

interface ReopenedDocumentChipProps {
  readonly period: string;
  readonly openUntil: string;
  readonly reason: string;
  readonly openedBy: string;
  readonly timeZoneId?: string | null | undefined;
}

/**
 * ✎ DOCUX L8 (№9): «відкрито для документа до …» — ЧИП у рядку стану (хто, чому — у ⓘ і для читалки), а не банер.
 * Пояснення чипа — опис (`aria-describedby`), не частина назви кнопки.
 *
 * ✎ b27 route-budget: окремий лінивий чанк — чип є лише в закритому місяці з діючим винятком (рідкісний стан),
 * тож його код не лежить у чанку маршруту `DocumentPage`.
 */
export function ReopenedDocumentChip({ period, openUntil, reason, openedBy, timeZoneId }: ReopenedDocumentChipProps): JSX.Element {
  const reopenDetailId = useId();
  const body = t('document.reopen.activeBody', { period, reason, by: openedBy });

  return (
    <span data-testid="document-period-reopened">
      <Popover position="bottom-start" withArrow shadow="md" width={360}>
        <Popover.Target>
          <Badge
            component="button"
            type="button"
            size="sm"
            variant="transparent"
            radius="xs"
            c={badgeLook('info').text}
            bg={badgeLook('info').bg}
            styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 500, cursor: 'pointer' } }}
            aria-describedby={reopenDetailId}
          >
            {`${t('document.reopen.activeTitle', { until: untilTextInZone(openUntil, timeZoneId) })} ⓘ`}
          </Badge>
        </Popover.Target>
        <Popover.Dropdown>
          <Text size="sm">{body}</Text>
        </Popover.Dropdown>
      </Popover>
      <VisuallyHidden id={reopenDetailId}>{` ${body}`}</VisuallyHidden>
    </span>
  );
}
