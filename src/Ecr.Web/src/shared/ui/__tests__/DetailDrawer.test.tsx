import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import type { JSX } from 'react';
import { theme } from '@/shared/theme/theme';
import { DetailDrawer, WideViewportQuery, useDetailPanel } from '@/shared/ui/DetailDrawer';

/**
 * `DetailDrawer` — directive #15 §2, layer 2: «`position="right"`,
 * `withOverlay={false}` at ≥ 1200 px (the page stays alive), with an overlay on
 * narrow ones; the URL — `?panel=` via the existing `useUrlState`».
 *
 * ⛔ «The page stays alive» is NOT a synonym of «no dimming». A drawer with
 * a focus trap and scroll lock kills the page behind it just as
 * reliably, merely unnoticeably to the eye. So on a wide screen here
 * three different things are checked: there is no overlay, focus is NOT stolen, a click on a
 * button behind reaches its handler and does not close the drawer.
 */

const Panel = 'user-7';

/** Shows the URL next to the drawer: the state must live in `?panel=`, not in `useState`. */
function LocationProbe(): JSX.Element {
  const location = useLocation();

  return <span data-testid="search">{location.search}</span>;
}

function stubViewport(wide: boolean): void {
  vi.stubGlobal('matchMedia', (query: string) => ({
    matches: wide && query === WideViewportQuery,
    media: query,
    onchange: null,
    addEventListener: () => {},
    removeEventListener: () => {},
    addListener: () => {},
    removeListener: () => {},
    dispatchEvent: () => false,
  }));
}

/** Lets Mantine's deferred trap focus transfer fire. */
async function settle(): Promise<void> {
  await new Promise((resolve) => {
    setTimeout(resolve, 0);
  });
  await new Promise((resolve) => {
    setTimeout(resolve, 0);
  });
}

function scene(url: string, onOutside: () => void, onClose: () => void): JSX.Element {
  return (
    <MantineProvider theme={theme}>
      <MemoryRouter initialEntries={[url]}>
        <button type="button" data-testid="outside" onClick={onOutside}>
          Still clickable
        </button>

        <DetailDrawer
          panelId={Panel}
          title="Ivanov, P."
          subtitle="p.ivanov"
          closeLabel="Close details"
          footer={<button type="button">Save</button>}
          onClose={onClose}
        >
          <p data-testid="panel-body">Last sign-in: 2026-09-18</p>
        </DetailDrawer>

        <LocationProbe />
      </MemoryRouter>
    </MantineProvider>
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('DetailDrawer — адреса керує шторкою (ФВ-14.29)', () => {
  it('L2: без ?panel= шторки немає (закрита за замовчуванням)', () => {
    stubViewport(false);
    render(scene('/admin/security', () => {}, () => {}));

    /*
     * ⚠ The CONTENT is checked, not the root: Mantine always leaves an empty root
     * drawer node in the DOM (`ModalBase` draws a `Box` regardless of
     * `opened`, only the content is conditional). Measured — exactly so, and the assertion
     * «there is no `[data-panel]` node» would be false about the library, not about
     * our behaviour.
     */
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByText('Ivanov, P.')).toBeNull();
    expect(screen.queryByTestId('panel-body')).toBeNull();
    expect(document.querySelectorAll('.mantine-Drawer-overlay')).toHaveLength(0);
  });

  it('?panel=<інший> ЦЮ шторку не відкриває', () => {
    stubViewport(false);
    render(scene('/admin/security?panel=role-3', () => {}, () => {}));

    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('?panel=user-7 відкриває саме її, із заголовком і підзаголовком', () => {
    stubViewport(false);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    const drawer = screen.getByRole('dialog');

    expect(drawer.closest('[data-panel]')?.getAttribute('data-panel')).toBe(Panel);
    expect(screen.getByText('Ivanov, P.')).toBeDefined();
    expect(screen.getByText('p.ivanov')).toBeDefined();
    expect(screen.getByTestId('panel-body')).toBeDefined();
  });

  it('стан переживає перемальовування: він в адресі, а не в useState', () => {
    stubViewport(false);
    const view = render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    expect(screen.getByTestId('search').textContent).toBe(`?panel=${Panel}`);

    view.rerender(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    expect(screen.getByRole('dialog')).toBeDefined();
    expect(screen.getByTestId('search').textContent).toBe(`?panel=${Panel}`);
  });

  it('закривання ПРИБИРАЄ параметр з адреси, а не лишає хвіст', async () => {
    stubViewport(false);
    const user = userEvent.setup();
    const onClose = vi.fn();

    render(scene(`/admin/security?panel=${Panel}`, () => {}, onClose));

    await user.click(screen.getByRole('button', { name: 'Close details' }));

    await waitFor(() => {
      expect(screen.getByTestId('search').textContent).toBe('');
    });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('кнопка закривання має ім’я з пропа, а не лише значок', () => {
    stubViewport(false);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    expect(screen.getByRole('button', { name: 'Close details' })).toBeDefined();
  });
});

describe('DetailDrawer — ≥ 1200 px: сторінка лишається живою', () => {
  it('оверлея НЕМАЄ', () => {
    stubViewport(true);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    expect(screen.getByRole('dialog')).toBeDefined();
    expect(document.querySelector('[data-wide]')?.getAttribute('data-wide')).toBe('true');
    expect(document.querySelectorAll('.mantine-Drawer-overlay')).toHaveLength(0);
  });

  it('batch-4 P3: немодальна шторка — без aria-modal, роль dialog лишається', async () => {
    stubViewport(true);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    const dialog = screen.getByRole('dialog');
    await waitFor(() => {
      expect(dialog.hasAttribute('aria-modal')).toBe(false);
    });
  });

  it('фокус НЕ викрадено: він лишається там, де був', async () => {
    stubViewport(true);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    const outside = screen.getByTestId('outside');
    outside.focus();

    await settle();

    /*
     * ⛔ This is the «page stays alive». Removing only the dimming and
     * leaving `trapFocus` would mean making a modal window without dimming:
     * the eye sees a working page, the keyboard cannot leave it.
     */
    expect(document.activeElement).toBe(outside);
  });

  it('клік по кнопці ПОЗАДУ доходить до обробника і шторку не закриває', async () => {
    stubViewport(true);
    const user = userEvent.setup();
    const onOutside = vi.fn();

    render(scene(`/admin/security?panel=${Panel}`, onOutside, () => {}));

    await user.click(screen.getByTestId('outside'));

    /*
     * ⚠ The limit of this assertion is named honestly: jsdom has no layout, so
     * the overlay does NOT intercept clicks even when it is present (Mantine closes the
     * drawer from the overlay's own `onClick`, not via a document listener). The mutation
     * «remove all four props» did not fail this test — it failed two
     * neighbouring ones. That is, the real proof of «the page is alive» is the ABSENCE of the overlay and the
     * untouched focus above; this test merely keeps the handler from disappearing.
     */
    expect(onOutside).toHaveBeenCalledTimes(1);
    expect(screen.getByRole('dialog')).toBeDefined();
    expect(screen.getByTestId('search').textContent).toBe(`?panel=${Panel}`);
  });
});

describe('DetailDrawer — вузький екран: це модальний шар', () => {
  it('оверлей Є', () => {
    stubViewport(false);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    expect(document.querySelector('[data-wide]')?.getAttribute('data-wide')).toBe('false');
    expect(document.querySelectorAll('.mantine-Drawer-overlay')).toHaveLength(1);
  });

  it('batch-4 P3: модальний шар лишається з aria-modal="true"', async () => {
    stubViewport(false);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    await settle();
    expect(screen.getByRole('dialog').getAttribute('aria-modal')).toBe('true');
  });

  it('фокус переходить УСЕРЕДИНУ шторки (пастка увімкнена)', async () => {
    stubViewport(false);
    render(scene(`/admin/security?panel=${Panel}`, () => {}, () => {}));

    const outside = screen.getByTestId('outside');
    outside.focus();

    await settle();

    const drawer = screen.getByRole('dialog');

    // The mirror of the wide case: there focus stayed outside — here it
    // must be inside, otherwise «overlay is present» proves nothing.
    await waitFor(() => {
      expect(drawer.contains(document.activeElement)).toBe(true);
    });
    expect(document.activeElement).not.toBe(outside);
  });
});

describe('DetailDrawer — елемент без даних не малюється (D15-06)', () => {
  it('без footer рядка кнопок немає; з footer — є', () => {
    stubViewport(false);

    const view = render(
      <MantineProvider theme={theme}>
        <MemoryRouter initialEntries={[`/x?panel=${Panel}`]}>
          <DetailDrawer panelId={Panel} title="Ivanov, P." closeLabel="Close details">
            <p data-testid="panel-body">body</p>
          </DetailDrawer>
        </MemoryRouter>
      </MantineProvider>,
    );

    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    view.rerender(
      <MantineProvider theme={theme}>
        <MemoryRouter initialEntries={[`/x?panel=${Panel}`]}>
          <DetailDrawer
            panelId={Panel}
            title="Ivanov, P."
            closeLabel="Close details"
            footer={<button type="button">Save</button>}
          >
            <p data-testid="panel-body">body</p>
          </DetailDrawer>
        </MemoryRouter>
      </MantineProvider>,
    );

    expect(screen.getByRole('button', { name: 'Save' })).toBeDefined();
  });

  it('порожній підзаголовок не малює порожнього рядка', () => {
    stubViewport(false);

    render(
      <MantineProvider theme={theme}>
        <MemoryRouter initialEntries={[`/x?panel=${Panel}`]}>
          <DetailDrawer panelId={Panel} title="Ivanov, P." subtitle="" closeLabel="Close details">
            <p>body</p>
          </DetailDrawer>
        </MemoryRouter>
      </MantineProvider>,
    );

    const title = screen.getByText('Ivanov, P.').parentElement;

    expect(title?.querySelectorAll('p')).toHaveLength(1);
  });
});

/**
 * A page like `ListPage` (Jobs, Consistency): the drawer is mounted only on
 * `?panel=`, i.e. ALREADY open, and disappears together with the parameter. Mantine's
 * `returnFocus` does not see such a transition.
 */
function MountOnPanel(): JSX.Element {
  const [panel, setPanel] = useDetailPanel();

  return (
    <>
      <button type="button" data-testid="opener" onClick={() => setPanel(Panel)}>
        Open job
      </button>
      <button type="button" data-testid="elsewhere">
        Elsewhere
      </button>
      {panel !== null && (
        <DetailDrawer panelId={panel} title="Recalculate" closeLabel="Close details">
          <button type="button" data-testid="inside">
            Retry
          </button>
        </DetailDrawer>
      )}
    </>
  );
}

function mountOnPanelScene(): JSX.Element {
  return (
    <MantineProvider theme={theme}>
      <MemoryRouter initialEntries={['/admin/jobs']}>
        <MountOnPanel />
        <LocationProbe />
      </MemoryRouter>
    </MantineProvider>
  );
}

describe('DetailDrawer — після закриття фокус вертається на відкривач (batch-2-a, дефект 1)', () => {
  it('вузький екран: Escape у шторці, змонтованій уже відкритою, — фокус на відкривачі, не на body', async () => {
    stubViewport(false);
    const user = userEvent.setup();
    render(mountOnPanelScene());

    const opener = screen.getByTestId('opener');
    opener.focus();
    await user.keyboard('{Enter}');

    const drawer = await screen.findByRole('dialog');
    await waitFor(() => {
      expect(drawer.contains(document.activeElement)).toBe(true);
    });

    await user.keyboard('{Escape}');

    await waitFor(() => {
      expect(screen.getByTestId('search').textContent).toBe('');
    });
    await waitFor(() => {
      expect(document.activeElement).toBe(opener);
    });
  });

  it('широкий екран: фокус був у шторці — після Escape він на відкривачі', async () => {
    stubViewport(true);
    const user = userEvent.setup();
    render(mountOnPanelScene());

    const opener = screen.getByTestId('opener');
    opener.focus();
    await user.keyboard('{Enter}');

    screen.getByTestId('inside').focus();
    await user.keyboard('{Escape}');

    await waitFor(() => {
      expect(screen.getByTestId('search').textContent).toBe('');
    });
    await waitFor(() => {
      expect(document.activeElement).toBe(opener);
    });
  });

  it('широкий екран: людина вже пішла на інше поле — фокус НЕ висмикується назад', async () => {
    stubViewport(true);
    const user = userEvent.setup();
    render(mountOnPanelScene());

    const opener = screen.getByTestId('opener');
    opener.focus();
    await user.keyboard('{Enter}');
    await screen.findByRole('dialog');

    const elsewhere = screen.getByTestId('elsewhere');
    elsewhere.focus();
    await user.keyboard('{Escape}');

    await waitFor(() => {
      expect(screen.getByTestId('search').textContent).toBe('');
    });
    await settle();

    expect(document.activeElement).toBe(elsewhere);
  });
});
