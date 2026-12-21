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
 * ✎ DOCUX L8 (№9): "opened for the document until …" — a CHIP in the status row (who, why — in ⓘ and for the reader), not a banner.
 * The chip's explanation is a description (`aria-describedby`), not part of the button name.
 *
 * ✎ b27 route-budget: a separate lazy chunk — the chip exists only in a closed month with an active exception (a rare state),
 * so its code does not lie in the `DocumentPage` route chunk.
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
