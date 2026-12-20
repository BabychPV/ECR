import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Button, MantineProvider, Modal, Select, TextInput, Textarea } from '@mantine/core';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';
import { DialogFooter, FormModal } from '@/shared/ui/FormModal';

/**
 * Dialog shell (AC-1 of card `integ-fx-ui-dialogs-fields`; tester 06.12, G1: B-01…B-06, B-18, C-05).
 *
 * ⛔ Proof that the behaviour did NOT EXIST: the first description is a bare `Modal` of the same shape (field + Cancel + Save), as in the dialogs of the new
 * version, sheet, row, user and channel before the fix. `Enter` in the field does nothing there, and `Esc` after typing
 * silently closes the dialog.
 */

function Bare({ onSave, onClose }: { readonly onSave: () => void; readonly onClose: () => void }): JSX.Element {
  return (
    <MantineProvider>
      <Modal opened onClose={onClose} title="New version">
        <TextInput label="Version" data-autofocus />
        <Button variant="default" onClick={onClose}>
          Cancel
        </Button>
        <Button onClick={onSave}>Save</Button>
      </Modal>
    </MantineProvider>
  );
}

function Host({
  onSave,
  onClose,
  disabled = false,
  withTextarea = false,
}: {
  readonly onSave: () => void;
  readonly onClose: () => void;
  readonly disabled?: boolean;
  readonly withTextarea?: boolean;
}): JSX.Element {
  const [opened, setOpened] = useState(true);
  const close = (): void => {
    onClose();
    setOpened(false);
  };

  return (
    <MantineProvider theme={withTestDefaults(theme)}>
      <FormModal opened={opened} onClose={close} title="New version">
        <TextInput label="Version" data-autofocus />
        {withTextarea && <Textarea label="Comment" />}
        <DialogFooter>
          <Button variant="default" onClick={close}>
            Cancel
          </Button>
          <Button disabled={disabled} onClick={onSave}>
            Save
          </Button>
        </DialogFooter>
      </FormModal>
    </MantineProvider>
  );
}

afterEach(() => {
  cleanup();
});

describe('до правки — голий Modal', () => {
  it('Enter у полі нічого не зберігає, Esc після введеного мовчки закриває', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    const onClose = vi.fn();
    render(<Bare onSave={onSave} onClose={onClose} />);

    await user.type(await screen.findByLabelText('Version'), '2{Enter}');
    expect(onSave).not.toHaveBeenCalled();

    await user.keyboard('{Escape}');
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});

describe('FormModal — Enter = основна дія', () => {
  it('Enter у текстовому полі натискає Save рівно раз (обробник і на вмісті, і на корені — натиск один)', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    render(<Host onSave={onSave} onClose={vi.fn()} />);

    await user.type(await screen.findByLabelText('Version'), '2{Enter}');

    expect(onSave).toHaveBeenCalledTimes(1);
  });

  it('вимкнений Save Enter не натискає', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    render(<Host onSave={onSave} onClose={vi.fn()} disabled />);

    await user.type(await screen.findByLabelText('Version'), '2{Enter}');

    expect(onSave).not.toHaveBeenCalled();
  });

  it('Enter у textarea переносить рядок, Ctrl+Enter — зберігає', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    render(<Host onSave={onSave} onClose={vi.fn()} withTextarea />);

    const comment = await screen.findByLabelText('Comment');
    await user.type(comment, 'a{Enter}b');
    expect(onSave).not.toHaveBeenCalled();
    expect((comment as HTMLTextAreaElement).value).toBe('a\nb');

    await user.keyboard('{Control>}{Enter}{/Control}');
    expect(onSave).toHaveBeenCalledTimes(1);
  });
});

describe('FormModal — Esc і фон із незбереженим', () => {
  it('без введеного Esc закриває одразу', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(<Host onSave={vi.fn()} onClose={onClose} />);

    await screen.findByLabelText('Version');
    await user.keyboard('{Escape}');

    expect(onClose).toHaveBeenCalledTimes(1);
    expect(screen.queryByTestId('dialog-discard')).toBeNull();
  });

  it('з введеним Esc питає; «Keep editing» лишає введене, «Discard» закриває', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(<Host onSave={vi.fn()} onClose={onClose} />);

    const field = await screen.findByLabelText('Version');
    await user.type(field, '7');
    await user.keyboard('{Escape}');

    expect(onClose).not.toHaveBeenCalled();
    expect(await screen.findByText('Discard unsaved changes?')).toBeTruthy();
    // Focus is on the safe action: Enter here does not lose what was typed.
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId('dialog-keep-editing')));

    await user.click(screen.getByTestId('dialog-keep-editing'));
    expect(screen.queryByTestId('dialog-discard')).toBeNull();
    expect((screen.getByLabelText('Version') as HTMLInputElement).value).toBe('7');

    await user.keyboard('{Escape}');
    await user.click(await screen.findByTestId('dialog-discard-confirm'));
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('з введеним клік по фону теж питає, а не закриває', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(<Host onSave={vi.fn()} onClose={onClose} />);

    await user.type(await screen.findByLabelText('Version'), '7');
    const overlay = document.querySelector('.mantine-Modal-overlay');
    expect(overlay).not.toBeNull();
    fireEvent.click(overlay as Element);

    expect(onClose).not.toHaveBeenCalled();
    expect(await screen.findByTestId('dialog-discard')).toBeTruthy();
  });

  it('явна Cancel у футері закриває без питання — людина сама сказала «скасувати»', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(<Host onSave={vi.fn()} onClose={onClose} />);

    await user.type(await screen.findByLabelText('Version'), '7');
    await user.click(screen.getByRole('button', { name: 'Cancel' }));

    expect(onClose).toHaveBeenCalledTimes(1);
    expect(screen.queryByTestId('dialog-discard')).toBeNull();
  });
});

describe('FormModal — футер і висота', () => {
  it('рядок кнопок позначений як футер діалогу (липкий і притиснутий донизу — FormModal.css)', async () => {
    render(<Host onSave={vi.fn()} onClose={vi.fn()} />);

    const save = await screen.findByRole('button', { name: 'Save' });
    const footer = save.closest('[data-dialog-footer]');
    expect(footer?.classList.contains('ecr-dlg-footer')).toBe(true);
    expect(footer?.closest('.ecr-dlg-body')).not.toBeNull();
    expect(screen.getByRole('dialog').classList.contains('ecr-dlg-content')).toBe(true);
  });
});

describe('огляд b3716df70: вибір зі списку — теж введене; вікна перегляду не питають', () => {
  it('змінено лише Select — Esc питає «Discard?»', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <FormModal opened onClose={onClose} title="Column">
          <Select label="Type" data={['Decimal', 'String']} data-autofocus />
          <DialogFooter>
            <Button onClick={vi.fn()}>Save</Button>
          </DialogFooter>
        </FormModal>
      </MantineProvider>,
    );

    await user.click(await screen.findByRole('textbox', { name: 'Type' }));
    await user.click(await screen.findByRole('option', { name: 'String' }));
    await user.keyboard('{Escape}');

    expect(onClose).not.toHaveBeenCalled();
    expect(await screen.findByTestId('dialog-discard')).toBeTruthy();
  });

  it('ResizableModal без guard (перегляд, симуляція) — Esc закриває одразу навіть після введення', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <ResizableModal sizeKey="test.simulate" opened onClose={onClose} title="Simulate">
          <TextInput label="Period" data-autofocus />
        </ResizableModal>
      </MantineProvider>,
    );

    await user.type(await screen.findByLabelText('Period'), '2026-05');
    await user.keyboard('{Escape}');

    expect(onClose).toHaveBeenCalledTimes(1);
    expect(screen.queryByTestId('dialog-discard')).toBeNull();
  });
});

describe('✎ fx-dialogs-lows (AC-2, AC-5)', () => {
  it('Enter у справжньому searchable Select вибирає пункт і НЕ зберігає форму', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <FormModal opened onClose={vi.fn()} title="Column">
          <Select label="Type" data={['Decimal', 'String']} searchable />
          <DialogFooter>
            <Button onClick={onSave}>Save</Button>
          </DialogFooter>
        </FormModal>
      </MantineProvider>,
    );

    const select = await screen.findByRole('textbox', { name: 'Type' });
    await user.click(select);
    await user.keyboard('{ArrowDown}{Enter}');

    expect(onSave).not.toHaveBeenCalled();
    expect((select as HTMLInputElement).value).not.toBe('');
  });

  it('Enter на сфокусованій Save — один виклик, а не два (клавіша + підміна кліку)', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    render(<Host onSave={onSave} onClose={vi.fn()} />);

    (await screen.findByRole('button', { name: 'Save' })).focus();
    await user.keyboard('{Enter}');

    expect(onSave).toHaveBeenCalledTimes(1);
  });

  it('висота лишається максимумом, але скидається зі зміною resetKey (крок майстра коротший — діалог стискається)', async () => {
    let height = 500;
    const callbacks: (() => void)[] = [];
    const original = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'offsetHeight');
    Object.defineProperty(HTMLElement.prototype, 'offsetHeight', { configurable: true, get: () => height });
    vi.stubGlobal(
      'ResizeObserver',
      class {
        constructor(callback: () => void) {
          callbacks.push(callback);
        }

        observe(): void {
          callbacks[callbacks.length - 1]?.();
        }

        disconnect(): void {}

        unobserve(): void {}
      },
    );
    try {
      const view = (key: number): JSX.Element => (
        <MantineProvider theme={withTestDefaults(theme)}>
          <FormModal opened onClose={vi.fn()} title="Step" resetKey={key}>
            <TextInput label="Field" />
          </FormModal>
        </MantineProvider>
      );
      const { rerender } = render(view(1));
      const content = (await screen.findByRole('dialog')) as HTMLElement;
      await waitFor(() => expect(content.style.minHeight).toContain('500px'));

      height = 300;
      callbacks[callbacks.length - 1]?.();
      expect(content.style.minHeight).toContain('500px');

      rerender(view(2));
      await waitFor(() => expect(content.style.minHeight).toContain('300px'));
    } finally {
      vi.unstubAllGlobals();
      if (original !== undefined) Object.defineProperty(HTMLElement.prototype, 'offsetHeight', original);
    }
  });
});
