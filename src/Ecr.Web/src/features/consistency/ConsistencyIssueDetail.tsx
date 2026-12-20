import type { JSX } from 'react';
import { Stack, Text, Title } from '@mantine/core';
import type { ConsistencyIssue } from '@/api/types';
import { t } from '@/shared/i18n';
import { consistencyFindingText } from './consistencyFindingText';
import { FindingLinks } from './FindingLinks';
import { KeyValue } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';

/**
 * Contents of the finding drawer (UI-20; mockup `screens-ops.js` `/admin/consistency`,
 * `drawer`).
 *
 * ⚠ LAZY chunk: the drawer is closed by default (`L2`).
 *
 * ⛔ Only what `ConsistencyIssueView` returns. The mockup sections "What this
 * means" / "What to do", "Where" (document/sheet/cell), "Last seen" and
 * "Found by" are NOT here: the server returns no data for them (`D15-06`, the TODO contract
 * in the readiness letter), and invented text is worse than none.
 */
export default function ConsistencyIssueDetail({ issue }: { readonly issue: ConsistencyIssue }): JSX.Element {
  // Catalog envelope → interface language; an old raw text — as is, with a note about the language (`consistencyFindingText`).
  const finding = consistencyFindingText(issue.message);

  return (
    <Stack gap="md">
      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('consistency.what')}
        </Title>
        <Text size="sm">{finding.text}</Text>
        {/* ✎ 24.11: navigation to the finding's place — the document for the period, the methodology (from the envelope substitutions). */}
        <FindingLinks message={issue.message} />
        {!finding.translated && (
          <Text size="xs" c="dimmed">
            {t('consistency.messageLanguage')}
          </Text>
        )}
      </Stack>

      <div data-allow-dotted>
        <KeyValue
          items={[
            { label: t('consistency.rule'), value: issue.ruleCode, mono: true },
            {
              label: t('consistency.entity'),
              value:
                issue.entityType === null
                  ? ''
                  : `${issue.entityType}${issue.entityId === null ? '' : ` · ${String(issue.entityId)}`}`,
              mono: true,
            },
            // ⚠ Without "Resolved": the journal is a snapshot (human decision 12.11), a false finding is removed by the check.
            { label: t('consistency.when'), value: <Timestamp value={issue.detectedAt} /> },
          ]}
        />
      </div>
    </Stack>
  );
}
