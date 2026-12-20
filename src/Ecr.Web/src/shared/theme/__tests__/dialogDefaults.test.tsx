import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider, NumberInput, Select, TextInput, Textarea } from '@mantine/core';
import type { JSX, ReactNode } from 'react';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';

/**
 * Dialog and field defaults in the THEME (`dialogDefaults.ts`; tester 06.12, G1/G2; AC-1, AC-4 of card
 * `integ-fx-ui-dialogs-fields`). The rule is one for ~170 dialogs and all fields, so the check is on bare
 * Mantine components under the app theme, without any wrapper.
 */

function mount(node: ReactNode): JSX.Element {
  return <MantineProvider theme={withTestDefaults(theme)}>{node}</MantineProvider>;
}

/** Order of the field wrapper parts in the DOM: label / input / description / error. */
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

    // Between the label and the field there is nothing in BOTH: the height "above the frame" is the same, the frames are on one line.
    expect(order(screen.getByLabelText('Valid from')).slice(0, 2)).toEqual(['label', 'input']);
    expect(order(screen.getByLabelText('Valid to')).slice(0, 2)).toEqual(['label', 'input']);
  });
});
