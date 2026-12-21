import { describe, it, expect, beforeEach, vi } from 'vitest';
import { fireEvent, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';

/**
 * The page header takes focus on mount, but does not take away focus that the person already set themselves
 * (e2e `gridPasteAfterEditor`: `focusin` on the heading disarms paste; `navbarCollapse`: Enter on
 * the menu button, while focus falls on `h1`). The module is reloaded in every test: "the first
 * mount after loading" is module state.
 */

async function mount(): Promise<HTMLElement> {
  const { PageHeader } = await import('@/shared/ui/PageHeader');
  const view = render(
    <MantineProvider>
      <MemoryRouter>
        <main>
          <PageHeader title="Periods" />
        </main>
      </MemoryRouter>
    </MantineProvider>,
  );

  return view.getByRole('heading', { level: 1 });
}

function focusButton(parent: HTMLElement): HTMLButtonElement {
  const button = document.createElement('button');
  parent.appendChild(button);
  button.focus();

  return button;
}

beforeEach(() => {
  vi.resetModules();
  document.body.innerHTML = '';
});

describe('PageHeader: фокус, який людина вже поставила', () => {
  it('нічого не сфокусовано — заголовок бере фокус', async () => {
    const heading = await mount();

    expect(document.activeElement).toBe(heading);
  });

  it('фокус у змісті сторінки (комірка сітки) — заголовок його не забирає', async () => {
    const { PageHeader } = await import('@/shared/ui/PageHeader');
    const host = document.createElement('div');
    document.body.appendChild(host);
    const main = document.createElement('main');
    host.appendChild(main);
    const cell = focusButton(main);
    const slot = document.createElement('div');
    main.appendChild(slot);

    const view = render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Periods" />
        </MemoryRouter>
      </MantineProvider>,
      { container: slot },
    );

    // ⛔ The mutation "unconditional focus" (old behaviour) gives focus to the heading.
    expect(document.activeElement).toBe(cell);
    expect(view.getByRole('heading', { level: 1 })).not.toBe(document.activeElement);
  });

  it('кнопка меню поза змістом, ПЕРШЕ монтування після завантаження — фокус лишається', async () => {
    const { PageHeader } = await import('@/shared/ui/PageHeader');
    const nav = document.createElement('nav');
    document.body.appendChild(nav);
    const toggle = focusButton(nav);
    const host = document.createElement('main');
    document.body.appendChild(host);

    render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Periods" />
        </MemoryRouter>
      </MantineProvider>,
      { container: host },
    );

    expect(document.activeElement).toBe(toggle);
  });

  it('фокус на посиланні меню при ПЕРЕХОДІ (не перше монтування) — заголовок його бере', async () => {
    const { PageHeader } = await import('@/shared/ui/PageHeader');
    const first = render(
      <MantineProvider>
        <MemoryRouter>
          <main>
            <PageHeader title="Periods" />
          </main>
        </MemoryRouter>
      </MantineProvider>,
    );
    first.unmount();

    const nav = document.createElement('nav');
    document.body.appendChild(nav);
    const link = document.createElement('a');
    link.href = '#';
    nav.appendChild(link);
    link.focus();
    expect(document.activeElement).toBe(link);

    const second = render(
      <MantineProvider>
        <MemoryRouter>
          <main>
            <PageHeader title="Units" />
          </main>
        </MemoryRouter>
      </MantineProvider>,
    );

    expect(document.activeElement).toBe(second.getByRole('heading', { level: 1 }));
  });

  it('людина вже діяла на екрані (Escape у редакторі), фокус тимчасово на body — заголовок мовчить', async () => {
    const { markRouteStart } = await import('@/shared/a11y/routeInteraction');
    const { PageHeader } = await import('@/shared/ui/PageHeader');
    markRouteStart();
    await new Promise((resolve) => setTimeout(resolve, 2));
    fireEvent.keyDown(document.body, { key: 'Escape' });
    expect(document.activeElement).toBe(document.body);

    const view = render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Periods" />
        </MemoryRouter>
      </MantineProvider>,
    );

    // ⛔ The mutation "without the on-screen actions check" gives focus to the heading.
    expect(document.activeElement).toBe(document.body);
    expect(view.getByRole('heading', { level: 1 })).not.toBe(document.activeElement);
  });

  it('клік, що запустив перехід, був ДО мітки маршруту — заголовок бере фокус', async () => {
    const { markRouteStart } = await import('@/shared/a11y/routeInteraction');
    const { PageHeader } = await import('@/shared/ui/PageHeader');
    fireEvent.pointerDown(document.body);
    await new Promise((resolve) => setTimeout(resolve, 2));
    markRouteStart();

    const view = render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Periods" />
        </MemoryRouter>
      </MantineProvider>,
    );

    expect(document.activeElement).toBe(view.getByRole('heading', { level: 1 }));
  });
});
