import type { JSX } from 'react';
import { Stack, Text, Title } from '@mantine/core';
import type { ApprovalRouteScope } from './approvalRoutesApi';
import { ScopedApprovalRouteEditor } from './ScopedApprovalRouteEditor';

/**
 * ✎ B155: a page section with the scope's route — an `h2` heading, an explanation under it (the section's `aria-describedby`) and
 * the editor. The template card (`{kind:'template'}`) and the security page (`{kind:'default'}`).
 */
export function ApprovalRouteSection({
  id,
  title,
  hint,
  scope,
}: {
  readonly id: string;
  readonly title: string;
  readonly hint: string;
  readonly scope: ApprovalRouteScope;
}): JSX.Element {
  const headingId = `approval-route-${id}`;
  const hintId = `${headingId}-hint`;

  return (
    <Stack
      component="section"
      gap="xs"
      aria-labelledby={headingId}
      aria-describedby={hintId}
      data-testid={`approval-route-section-${id}`}
      maw={880}
    >
      <Title order={2} size="h4" id={headingId}>
        {title}
      </Title>
      <Text size="sm" c="dimmed" id={hintId}>
        {hint}
      </Text>
      <ScopedApprovalRouteEditor scope={scope} />
    </Stack>
  );
}
