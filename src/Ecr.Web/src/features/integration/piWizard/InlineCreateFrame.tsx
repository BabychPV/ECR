import type { JSX, KeyboardEvent, ReactNode } from 'react';
import { Paper, Stack, Title } from '@mantine/core';
import { EcrApiError } from '@/api/client';

/**
 * Рамка вбудованої форми кроку 3 («+ New stream», «+ New registry»): форма всередині майстра, не новий діалог.
 *
 * ⛔ Esc закриває лише форму. Діалог майстра слухає Esc на `window` у фазі захоплення (Mantine `useModal`) — зупинити
 * подію звідси вже пізно; він пропускає Esc, лише коли в цілі стоїть `data-mantine-stop-propagation="true"`. Тому кожне
 * поле й кнопка форми несуть цей атрибут (`StopEsc`), а сама рамка ловить Esc і закриває форму. Esc у відкритому списку
 * вибору закриває спершу список (`aria-expanded`), форма лишається.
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

/** Атрибут, з яким Esc у полі не закриває діалог майстра (див. `InlineCreateFrame`). */
export const StopEsc = { 'data-mantine-stop-propagation': 'true' } as const;

/** Поле, яке сервер назвав у відмові (`extensions.field`), у нижньому регістрі; `null` — не назвав. */
export function refusedField(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const field = error.problem.extensions2?.['field'];

  return typeof field === 'string' ? field.toLowerCase() : null;
}

/** Ключ каталогу відмови (`messageKey`); `null` — немає. */
export function refusalKey(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const key = error.problem.extensions2?.['messageKey'];

  return typeof key === 'string' ? key : null;
}
