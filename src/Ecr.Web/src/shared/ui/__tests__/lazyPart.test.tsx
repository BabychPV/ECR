import { Suspense, useState, type JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { ErrorBoundary } from '@/app/ErrorBoundary';
import { lazyPart } from '../lazyPart';

/** A part inside a form that was not loaded, or is broken itself. */
beforeEach(() => void vi.spyOn(console, 'error').mockImplementation(() => undefined));
afterEach(() => vi.restoreAllMocks());

const offline = (): Promise<never> => Promise.reject(new TypeError('Failed to fetch dynamically imported module'));
const Field = ({ label }: { readonly label: string }): JSX.Element => <input aria-label={label} />;

function Form({ Part }: { readonly Part: ReturnType<typeof lazyPart<typeof Field>> }): JSX.Element {
  const [typed, setTyped] = useState('');
  const [open, setOpen] = useState(true);

  return (
    <form>
      <input aria-label="name" value={typed} onChange={(event) => setTyped(event.currentTarget.value)} />
      <button type="button" onClick={() => setOpen(!open)}>toggle</button>
      {open && <Suspense fallback="loading"><Part label="date" /></Suspense>}
    </form>
  );
}
const show = (Part: ReturnType<typeof lazyPart<typeof Field>>): void => {
  render(<MantineProvider><ErrorBoundary><Form Part={Part} /></ErrorBoundary></MantineProvider>);
  fireEvent.change(screen.getByLabelText('name'), { target: { value: 'typed' } });
};
const typed = (): string => (screen.getByLabelText('name') as HTMLInputElement).value;

it('not loaded: said in its place, the form keeps what was typed; «Try again» loads it', async () => {
  // As in a new Chromium: it returns a promise.
  vi.spyOn(HTMLElement.prototype, 'scrollIntoView').mockImplementation((() => Promise.resolve()) as () => void);
  const load = vi.fn<() => Promise<{ default: typeof Field }>>(offline);
  show(lazyPart(load));
  const again = await screen.findByRole('button', { name: /common\.partTryAgain/ });
  expect(screen.getByText(/common\.partNotLoaded/)).toBeDefined();
  expect(typed()).toBe('typed');

  load.mockResolvedValue({ default: Field });
  fireEvent.click(again);
  expect(await screen.findByLabelText('date')).toBeDefined();
  expect(typed()).toBe('typed');
});

it('closed and opened again after a failure: it is loaded anew', async () => {
  const load = vi.fn<() => Promise<{ default: typeof Field }>>(offline);
  show(lazyPart(load));
  await screen.findByRole('button', { name: /common\.partTryAgain/ });
  load.mockResolvedValue({ default: Field });
  fireEvent.click(screen.getByText('toggle'));
  fireEvent.click(screen.getByText('toggle'));
  expect(await screen.findByLabelText('date')).toBeDefined();
});

it('an error of the part itself is not called a failed load: it goes to the boundary above', async () => {
  const Broken = (_props: { readonly label: string }): JSX.Element => { throw new Error('broken'); };
  show(lazyPart(async () => ({ default: Broken as typeof Field })));
  expect(await screen.findByRole('alert')).toBeDefined();
  expect(screen.queryByText(/common\.partNotLoaded/)).toBeNull();
  expect(screen.queryByLabelText('name')).toBeNull();
});
