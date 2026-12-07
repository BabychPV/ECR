import { useCallback, useEffect, useState, type JSX, type KeyboardEvent, type MouseEvent } from 'react';
import type { DiscardPrompt as DiscardPromptType } from './DiscardPrompt';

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

  /**
   * Вибір пункту списку (`Select`/`MultiSelect`/`Combobox` Mantine): подій `input`/`change` він не дає, а випадний
   * список — у порталі, тож ловиться через дерево React (події порталу спливають до власника). Клік по `role=option`
   * або `Enter` у відкритому полі-списку — теж «введене».
   */
  readonly onClickCapture: (event: MouseEvent<HTMLElement>) => void;
  readonly onKeyDownCapture: (event: KeyboardEvent<HTMLElement>) => void;

  /** Рядок питання (або `null`) — у кінець тіла діалогу. */
  readonly prompt: JSX.Element | null;
}

/** Модуль рядка питання — один на застосунок, вантажиться при першому відкритті діалогу з охороною. */
let promptModule: Promise<typeof DiscardPromptType> | null = null;

function loadPrompt(): Promise<typeof DiscardPromptType> {
  promptModule ??= import('./DiscardPrompt').then((module) => module.DiscardPrompt);

  return promptModule;
}

export function useDialogGuard({ opened, onClose, guard, dirty }: DialogGuardOptions): DialogGuard {
  const [typed, setTyped] = useState(false);
  const [asking, setAsking] = useState(false);
  const [Prompt, setPrompt] = useState<typeof DiscardPromptType | null>(null);

  // ⚠ Рядок питання вантажиться, щойно відкрито діалог з охороною (не з маршрутом — бюджет D-132): до першого Esc він уже тут.
  useEffect(() => {
    if (!opened || !guard || Prompt !== null) return undefined;
    let live = true;
    void loadPrompt().then((component) => {
      if (live) setPrompt(() => component);
    });

    return () => {
      live = false;
    };
  }, [Prompt, guard, opened]);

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
    asking && opened && Prompt !== null ? <Prompt onKeep={() => setAsking(false)} onDiscard={discard} /> : null;

  const onClickCapture = useCallback(
    (event: MouseEvent<HTMLElement>): void => {
      if ((event.target as HTMLElement).closest?.('[role="option"]')) markTyped();
    },
    [markTyped],
  );

  const onKeyDownCapture = useCallback(
    (event: KeyboardEvent<HTMLElement>): void => {
      const target = event.target as HTMLElement;
      if (event.key === 'Enter' && target.getAttribute('role') === 'combobox' && target.getAttribute('aria-expanded') === 'true') {
        markTyped();
      }
    },
    [markTyped],
  );

  return { requestClose, onInputCapture: markTyped, onChangeCapture: markTyped, onClickCapture, onKeyDownCapture, prompt };
}
