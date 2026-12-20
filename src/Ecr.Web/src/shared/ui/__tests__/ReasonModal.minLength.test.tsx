import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, cleanup, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ReasonModal } from '@/shared/ui/ReasonModal';

/**
 * `minLength` in the reason dialog (directive No. 15, §2, Layer 2: `ReasonDialog` —
 * «`minLength`, button disabled until valid»).
 *
 * ⛔ What is proven is exactly the BOUNDARY, both sides of it. A test only on «nine characters —
 * disabled» would stay green in a component that never enables the button;
 * a test only on «ten — enabled» — in one that never disables it
 * (i.e. the current one, before this change).
 */
/**
 * ⚠ `minLength` is passed DIRECTLY, not via a spread
 * `{...(x === undefined ? {} : { minLength: x })}` — even though this is how optional props
 * are written in this repository under `exactOptionalPropertyTypes`
 * (`AsyncBoundary.test.tsx`). The reason is established by measurement: TypeScript does NOT
 * check extra fields in a spread, so with that form a prop removed from
 * the component gave NO `tsc` error at all — «no prop» would read as
 * «the prop is correct». Here the prop is declared as `number | undefined`, so
 * a direct assignment is legal and at the same time catches its disappearance.
 */
function show(props: { minLength?: number; onConfirm?: (reason: string) => void }): void {
  render(
    <MantineProvider>
      <ReasonModal
        opened
        title="Відхилити аркуш"
        label="Причина"
        confirmLabel="Відхилити"
        onConfirm={props.onConfirm ?? vi.fn()}
        onClose={vi.fn()}
        minLength={props.minLength}
      />
    </MantineProvider>,
  );
}

function type(value: string): void {
  fireEvent.change(screen.getByRole('textbox', { name: /Причина/ }), { target: { value } });
}

function confirm(): HTMLButtonElement {
  return screen.getByRole('button', { name: 'Відхилити' }) as HTMLButtonElement;
}

afterEach(() => {
  cleanup();
});

describe('ReasonModal: minLength — межа рівно на minLength', () => {
  it('на один символ менше за поріг кнопка ВИМКНЕНА', () => {
    show({ minLength: 10 });
    type('x'.repeat(9));

    expect(confirm().disabled).toBe(true);
  });

  it('рівно minLength — кнопка УВІМКНЕНА', () => {
    show({ minLength: 10 });
    type('x'.repeat(10));

    expect(confirm().disabled).toBe(false);
  });

  it('понад поріг — лишається увімкненою', () => {
    show({ minLength: 10 });
    type('x'.repeat(40));

    expect(confirm().disabled).toBe(false);
  });

  /**
   * ⛔ Whitespace does NOT satisfy the threshold, and this is not a trifle: what goes to the server is
   * `reason.trim()` (`onConfirm` in the component), so otherwise ten presses
   * of space would enable the button, the domain would receive an empty string and reject with
   * `ECR-DOC-0422` — exactly what the dialog was meant to prevent.
   */
  it('десять пробілів порогу не вдовольняють — рахуються символи після trim', () => {
    show({ minLength: 10 });
    type(' '.repeat(12));

    expect(confirm().disabled).toBe(true);
  });

  it('значуща причина з пробілами по краях проходить за своєю довжиною', () => {
    const onConfirm = vi.fn();
    show({ minLength: 10, onConfirm });
    type('  неповні дані  ');

    expect(confirm().disabled).toBe(false);

    confirm().click();
    expect(onConfirm).toHaveBeenCalledWith('неповні дані');
  });
});

/**
 * ⛔ The second half of the proof: without `minLength` the behaviour stayed VERBATIM
 * the current one — the threshold is one character, not zero. Zero would mean an enabled button over
 * an empty field, i.e. a guaranteed `422`, which is why the dialog exists.
 *
 * ⚠ This is also the mutation probe for «removed entirely»: if `minLength` disappears from
 * the component, the tests above stop compiling, while this one stays green —
 * i.e. «no prop» will never be read as «the prop is correct».
 */
describe('ReasonModal: без minLength поріг — один символ', () => {
  it('порожнє поле — кнопка вимкнена', () => {
    show({});

    expect(confirm().disabled).toBe(true);
  });

  it('один значущий символ — кнопка увімкнена', () => {
    show({});
    type('!');

    expect(confirm().disabled).toBe(false);
  });

  it('самі пробіли — кнопка вимкнена', () => {
    show({});
    type('   ');

    expect(confirm().disabled).toBe(true);
  });
});

describe('ReasonModal: maxLength', () => {
  it('передає межу в поле; без межі атрибута немає', async () => {
    const { rerender } = render(
      <MantineProvider>
        <ReasonModal opened title="T" label="L" confirmLabel="OK" maxLength={500} onConfirm={() => undefined} onClose={() => undefined} />
      </MantineProvider>,
    );

    expect((await screen.findByLabelText('L')).getAttribute('maxlength')).toBe('500');

    rerender(
      <MantineProvider>
        <ReasonModal opened title="T" label="L" confirmLabel="OK" onConfirm={() => undefined} onClose={() => undefined} />
      </MantineProvider>,
    );

    expect(screen.getByLabelText('L').hasAttribute('maxlength')).toBe(false);
  });
});
