import { useId, useState, type JSX, type ReactNode } from 'react';
import { Group, Stack, Title, UnstyledButton } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { MeQueryKey, type MeDto } from '@/shared/session/useSession';
import { readSectionChoices, writeSectionChoice } from './methodologySections';

/** Outline chevron — the same as in `CalculationResultsPanel` (no icon library in the chunk). */
function Chevron({ expanded }: { readonly expanded: boolean }): JSX.Element {
  return (
    <svg
      width={14}
      height={14}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d={expanded ? 'M6 9l6 6 6-6' : 'M9 6l6 6-6 6'} />
    </svg>
  );
}

interface MethodologySectionProps {
  /** Stable section identifier — the key of the remembered choice and `data-section`. */
  readonly sectionId: string;
  /** Section heading (already translated). */
  readonly title: string;
  /** Actions to the right of the heading (the "Add …" button); visible in the collapsed state too. */
  readonly actions?: ReactNode;
  /** State without a remembered choice. */
  readonly defaultExpanded?: boolean;
  readonly children: ReactNode;
}

/**
 * Collapsible section of the methodology version page (`KIT.md` §4 "Progressive
 * disclosure", `kit.js` `Collapsible`).
 *
 * ⚠ The button is INSIDE the heading (the "accordion" pattern, like `DocumentHeaderPanel`):
 * a screen reader hears the heading level and the `aria-expanded` state, and `aria-controls`
 * points at the body. The body is hidden with the `hidden` attribute and not unmounted:
 * panel requests and dialog drafts survive collapsing, and coming back does not
 * re-request the data.
 *
 * ⛔ EXPANDED by default: the methodology panels are on one screen, and collapsed from the first opening they
 * would look optional (the publication log is collapsed explicitly, `defaultExpanded={false}`). The person collapses it themselves,
 * and their choice is remembered.
 */
export function MethodologySection({
  sectionId,
  title,
  actions,
  defaultExpanded = true,
  children,
}: MethodologySectionProps): JSX.Element {
  const queryClient = useQueryClient();
  // ⚠ The user comes from the session cache, with no request of its own: there are nine sections on the page,
  // and none has the right to hit the network just for a storage key.
  const userId = queryClient.getQueryData<MeDto>(MeQueryKey)?.userId;
  const [expanded, setExpanded] = useState<boolean>(
    () => readSectionChoices(userId)[sectionId] ?? defaultExpanded,
  );
  const baseId = useId();
  const headingId = `${baseId}-h`;
  const bodyId = `${baseId}-b`;

  return (
    <section aria-labelledby={headingId} data-section={sectionId} data-expanded={expanded}>
      <Stack gap="sm">
        <Group justify="space-between" wrap="nowrap" gap="xs">
          <Title order={2} size="h5" id={headingId} style={{ minWidth: 0 }}>
            <UnstyledButton
              aria-expanded={expanded}
              aria-controls={bodyId}
              data-testid={`methodology-section-toggle-${sectionId}`}
              onClick={() => {
                const next = !expanded;
                writeSectionChoice(userId, sectionId, next);
                setExpanded(next);
              }}
              style={{
                display: 'inline-flex',
                alignItems: 'center',
                gap: 'var(--mantine-spacing-xs)',
                maxWidth: '100%',
                font: 'inherit',
              }}
            >
              <Chevron expanded={expanded} />
              <span>{title}</span>
            </UnstyledButton>
          </Title>
          {actions}
        </Group>

        <div id={bodyId} hidden={!expanded}>
          <Stack gap="sm">{children}</Stack>
        </div>
      </Stack>
    </section>
  );
}
