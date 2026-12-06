import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider, NumberInput, Select, TextInput, Textarea } from '@mantine/core';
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

describe('G1 — прокрутка під діалогом (C-05)', () => {
  it('смуга прокрутки сторінки лишається, поля в body немає — сторінка не зсувається (C-05, 15 px)', () => {
    const defaults = theme.components?.['Modal']?.defaultProps as { removeScrollProps?: { removeScrollBar?: boolean } };
    expect(defaults.removeScrollProps?.removeScrollBar).toBe(false);
  });
});
