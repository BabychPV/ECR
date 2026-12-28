import { useState, type JSX, type KeyboardEvent } from 'react';
import { ActionIcon, Button, Group, Popover, Stack, Text } from '@mantine/core';
import { useOpenStatus } from '@/features/documents/notices/useOpenStatus';
import { t } from '@/shared/i18n';
import './SinceSubmissionButton.css';

/** The colour of the frame of the changed cells: the number and the cells are seen as one thing. */
const FrameColour = 'var(--ecr-cell-since-submission)';

interface SinceSubmissionButtonProps {
  /** Changed cells that were counted; `more` - there are at least so many. */
  readonly count: number;
  readonly more: boolean;
  readonly sentences: readonly string[];
  /** `null` - no cell to go to. */
  readonly next: (() => void) | null;
  /** The Messages tab of the inspector can be opened from here. */
  readonly details: boolean;
}

function Glyph({ d }: { readonly d: string }): JSX.Element {
  return (
    <svg width={16} height={16} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={d} />
    </svg>
  );
}

/**
 * «Changed since the submission» left of «Discussion»: an icon with the number, the sentence in a popover.
 *
 * The arrow beside it goes on from cell to cell: the popover closes when it sends the person to a cell, so it never covers that cell.
 */
export function SinceSubmissionButton({ count, more, sentences, next, details }: SinceSubmissionButtonProps): JSX.Element {
  const [opened, setOpened] = useState(false);
  const [button, setButton] = useState<HTMLButtonElement | null>(null);
  const openStatus = useOpenStatus();
  const sentence = sentences.join(' ');
  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.key !== 'Escape' || !opened) return;
    event.preventDefault();
    event.stopPropagation();
    setOpened(false);
    button?.focus();
  };

  return (
    <>
      <Popover opened={opened} onChange={setOpened} closeOnEscape={false} trapFocus position="bottom-end" withArrow shadow="md" width={360}>
        <Popover.Target>
          <Button
            ref={setButton}
            size="xs"
            variant="default"
            c={FrameColour}
            className="ecr-since-submission-btn"
            aria-label={sentence}
            title={sentence}
            leftSection={<Glyph d="M3 4h18v16H3zM12 8.5l4 7H8z" />}
            onClick={() => setOpened((value) => !value)}
            onKeyDown={onKeyDown}
            data-testid="since-submission-button"
            data-since-submission-count={String(count)}
          >
            {count === 0 ? '?' : `${String(count)}${more ? '+' : ''}`}
          </Button>
        </Popover.Target>
        <Popover.Dropdown aria-label={sentence} onKeyDown={onKeyDown} data-testid="since-submission-popover">
          <Stack gap="xs">
            {sentences.map((text) => (
              <Text key={text} size="sm">
                {text}
              </Text>
            ))}
            <Group gap="xs">
              {next !== null && (
                <Button
                  size="xs"
                  onClick={() => {
                    setOpened(false);
                    next();
                  }}
                  data-testid="since-submission-popover-next"
                >
                  {t('grid.sinceSubmission.next')}
                </Button>
              )}
              {details && (
                <Button
                  size="xs"
                  variant="default"
                  onClick={() => {
                    setOpened(false);
                    // The inspector gives the focus back to what had it: this button goes away with the popover.
                    button?.focus();
                    openStatus();
                  }}
                  data-testid="since-submission-popover-details"
                >
                  {t('document.notices.details')}
                </Button>
              )}
            </Group>
          </Stack>
        </Popover.Dropdown>
      </Popover>
      {next !== null && (
        <ActionIcon
          size="sm"
          variant="subtle"
          c={FrameColour}
          aria-label={t('grid.sinceSubmission.next')}
          title={t('grid.sinceSubmission.next')}
          onClick={next}
          data-testid="since-submission-next"
        >
          <Glyph d="M5 12h14M13 6l6 6-6 6" />
        </ActionIcon>
      )}
    </>
  );
}
