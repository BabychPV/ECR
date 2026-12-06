import { useCallback, useEffect, useId, useRef, useState, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { hasText, t } from '@/shared/i18n';

/**
 * «Відкинути зміни?» для діалогу з НЕзбереженим введеним (G1, тестер 06.12: «Esc/бекдроп мовчки губить введене»).
 *
 * Неявне закриття — `Esc`, клік по фону, хрестик — з введеним питає, а без введеного закриває одразу (питання на
 * порожньому діалозі привчає відповідати «так», не читаючи; той самий аргумент, що в `Wizard.onExitUnsaved`). Явна
 * «Cancel» у футері діалогу кличе `onClose` власника напряму й не питає: людина сама сказала «скасувати».
 *
 * «Введене» — або `dirty` власника (знає точно), або будь-яка подія `input`/`change` у полях діалогу після
 * відкриття (працює без правки форми; повернений до початкового текст однаково вважається введеним — питання
 * зайве на один клік, а не втрата даних).
 *
 * ⚠ Питання — рядок усередині самого діалогу, а не другий `Modal` поверх: друга модалка ділила б пастку фокуса й
 * `Esc` з першою. Фокус стає на «Keep editing» (безпечна дія, як `L6` у `ConfirmModal`), повторний `Esc` чи клік по
 * фону знімають питання й лишають введене.
 */
export interface DialogGuardOptions {
  readonly opened: boolean;
  readonly onClose: () => void;

  /** `false` — діалог без даних (підтвердження, перегляд): закриття без питань. */
  readonly guard: boolean;

  /** Точна ознака власника; без неї — «було введення в поля після відкриття». */
  readonly dirty?: boolean | undefined;
}

export interface DialogGuard {
  /** Замість `onClose` власника для `Modal`: його кличуть `Esc`, фон і хрестик. */
  readonly requestClose: () => void;

  /** На обгортку вмісту діалогу: ловить введення в поля. */
  readonly onInputCapture: () => void;
  readonly onChangeCapture: () => void;

  /** Рядок питання (або `null`) — у кінець тіла діалогу. */
  readonly prompt: JSX.Element | null;
}

function text(key: string, fallback: string): string {
  return hasText(key) ? t(key) : fallback;
}

export function useDialogGuard({ opened, onClose, guard, dirty }: DialogGuardOptions): DialogGuard {
  const [typed, setTyped] = useState(false);
  const [asking, setAsking] = useState(false);

  // ⚠ Скидання на КОЖНЕ відкриття: введене попереднього разу не робить «брудним» новий діалог.
  useEffect(() => {
    if (!opened) return;
    setTyped(false);
    setAsking(false);
  }, [opened]);

  const isDirty = guard && (dirty ?? typed);

  const requestClose = useCallback((): void => {
    if (asking) {
      setAsking(false);

      return;
    }
    if (isDirty) setAsking(true);
    else onClose();
  }, [asking, isDirty, onClose]);

  const markTyped = useCallback((): void => {
    if (guard && dirty === undefined) setTyped(true);
  }, [dirty, guard]);

  const discard = useCallback((): void => {
    setAsking(false);
    onClose();
  }, [onClose]);

  const prompt =
    asking && opened ? <DiscardPrompt onKeep={() => setAsking(false)} onDiscard={discard} /> : null;

  return { requestClose, onInputCapture: markTyped, onChangeCapture: markTyped, prompt };
}

function DiscardPrompt({ onKeep, onDiscard }: { readonly onKeep: () => void; readonly onDiscard: () => void }): JSX.Element {
  const keep = useRef<HTMLButtonElement>(null);
  const titleId = useId();

  useEffect(() => {
    keep.current?.focus();
  }, []);

  return (
    <div className="ecr-dlg-discard" role="group" aria-labelledby={titleId} data-testid="dialog-discard" data-dialog-no-enter>
      <Text id={titleId} size="sm" fw={600} role="alert">
        {text('dialog.discardTitle', 'Discard unsaved changes?')}
      </Text>
      <Text size="sm" c="dimmed">
        {text('dialog.discardText', 'What you entered in this dialog will be lost.')}
      </Text>
      <Group justify="flex-end" gap="xs">
        <Button ref={keep} variant="default" onClick={onKeep} data-testid="dialog-keep-editing">
          {text('dialog.keepEditing', 'Keep editing')}
        </Button>
        <Button color="statusError" onClick={onDiscard} data-testid="dialog-discard-confirm">
          {text('dialog.discard', 'Discard')}
        </Button>
      </Group>
    </div>
  );
}
