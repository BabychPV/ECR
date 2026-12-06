import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Button, MantineProvider, Modal, NumberInput, Select, TextInput, Textarea } from '@mantine/core';
import type { JSX, ReactNode } from 'react';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';

/**
 * Дефолти діалогів і полів у ТЕМІ (`dialogDefaults.ts`; тестер 06.12, G1/G2; AC-1, AC-4 картки
 * `integ-fx-ui-dialogs-fields`). Правило — одне для ~170 діалогів і всіх полів, тож і перевірка — на голих
 * компонентах Mantine під темою застосунку, без жодної обгортки.
 */

function mount(node: ReactNode): JSX.Element {
  return <MantineProvider theme={withTestDefaults(theme)}>{node}</MantineProvider>;
}

/** Порядок частин обгортки поля в DOM: label / input / description / error. */
function order(field: HTMLElement): string[] {
  const root = field.closest('.mantine-InputWrapper-root');
  if (root === null) throw new Error('поле без обгортки');

  return Array.from(root.children).map((child) => {
    const cls = child.className;
    if (cls.includes('InputWrapper-label')) return 'label';
    if (cls.includes('InputWrapper-description')) return 'description';
    if (cls.includes('InputWrapper-error')) return 'error';

    return 'input';
  });
}

afterEach(() => {
  cleanup();
});

describe('G2 — підказка й помилка поля не зсувають рамку (AC-4)', () => {
  it.each([
    ['TextInput', (p: { label: string; description: string; error: string }) => <TextInput {...p} />],
    ['Textarea', (p: { label: string; description: string; error: string }) => <Textarea {...p} />],
    ['NumberInput', (p: { label: string; description: string; error: string }) => <NumberInput {...p} />],
    ['Select', (p: { label: string; description: string; error: string }) => <Select data={['a']} {...p} />],
  ])('%s: підпис, одразу під ним поле, далі підказка й помилка', (_name, make) => {
    render(mount(make({ label: 'Valid to', description: 'Inclusive', error: 'Too early' })));

    expect(order(screen.getByLabelText('Valid to'))).toEqual(['label', 'input', 'description', 'error']);
  });

  it('два поля ряду — з підказкою і без — мають однаковий шлях від підпису до рамки', () => {
    render(
      mount(
        <>
          <TextInput label="Valid from" />
          <TextInput label="Valid to" description="Inclusive" />
        </>,
      ),
    );

    // Між підписом і полем нічого немає в ОБОХ: висота «над рамкою» однакова, рамки — на одній лінії.
    expect(order(screen.getByLabelText('Valid from')).slice(0, 2)).toEqual(['label', 'input']);
    expect(order(screen.getByLabelText('Valid to')).slice(0, 2)).toEqual(['label', 'input']);
  });
});

describe('G1 — Enter у будь-якому Modal застосунку (AC-1)', () => {
  it('голий Modal під темою: Enter у полі натискає основну кнопку, небезпечну — ні', async () => {
    const user = userEvent.setup();
    const onSave = vi.fn();
    const onDelete = vi.fn();
    render(
      mount(
        <>
          <Modal opened onClose={() => {}} title="New channel">
            <TextInput label="Name" data-autofocus />
            <Button variant="default">Cancel</Button>
            <Button onClick={onSave}>Save</Button>
          </Modal>
          <Modal opened onClose={() => {}} title="Delete role">
            <TextInput label="Type the name" />
            <Button variant="default">Cancel</Button>
            <Button color="statusError" onClick={onDelete}>
              Delete
            </Button>
          </Modal>
        </>,
      ),
    );

    await user.type(await screen.findByLabelText('Name'), 'Mail{Enter}');
    expect(onSave).toHaveBeenCalledTimes(1);

    await user.type(screen.getByLabelText('Type the name'), 'Night{Enter}');
    expect(onDelete).not.toHaveBeenCalled();
  });

  it('прокрутку під діалогом тримає корінь документа, а не поле в body (зсув сторінки 15 px, C-05)', () => {
    const defaults = theme.components?.['Modal']?.defaultProps as { removeScrollProps?: { removeScrollBar?: boolean } };
    expect(defaults.removeScrollProps?.removeScrollBar).toBe(false);
  });
});
