import type { JSX, KeyboardEvent, ReactNode } from 'react';
import { Paper, Stack, Title } from '@mantine/core';
import { EcrApiError } from '@/api/client';

/**
 * Frame of the inline step 3 form ("+ New stream", "+ New registry"): a form inside the wizard, not a new dialog.
 *
 * ⛔ Esc closes only the form. The wizard dialog listens to Esc on `window` in the capture phase (Mantine `useModal`) — stopping
 * the event from here is already too late; it lets Esc through only when the target has `data-mantine-stop-propagation="true"`. So every
 * field and button of the form carries this attribute (`StopEsc`), and the frame itself catches Esc and closes the form. Esc in an open choice
 * list closes the list first (`aria-expanded`), the form stays.
 */
export function InlineCreateFrame({
  title,
  onCancel,
  children,
  testId,
}: {
  readonly title: string;
  readonly onCancel: () => void;
  readonly children: ReactNode;
  readonly testId: string;
}): JSX.Element {
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (event.key !== 'Escape') return;
    const target = event.target as HTMLElement;
    if (target.getAttribute('aria-expanded') === 'true') return;
    event.stopPropagation();
    onCancel();
  };

  return (
    <Paper withBorder radius="md" p="sm" onKeyDown={onKeyDown} data-wizard-inline={testId} role="group" aria-label={title}>
      <Stack gap="sm">
        <Title order={4} size="h6" fw={500}>
          {title}
        </Title>
        {children}
      </Stack>
    </Paper>
  );
}

/** The attribute with which Esc in a field does not close the wizard dialog (see `InlineCreateFrame`). */
export const StopEsc = { 'data-mantine-stop-propagation': 'true' } as const;

/** The field the server named in the refusal (`extensions.field`), in lower case; `null` — not named. */
export function refusedField(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const field = error.problem.extensions2?.['field'];

  return typeof field === 'string' ? field.toLowerCase() : null;
}

/** The refusal catalog key (`messageKey`); `null` — none. */
export function refusalKey(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const key = error.problem.extensions2?.['messageKey'];

  return typeof key === 'string' ? key : null;
}
