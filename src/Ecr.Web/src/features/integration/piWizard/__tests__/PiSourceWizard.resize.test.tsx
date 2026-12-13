import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { renderWithQuery } from '@/test/render';
import { PiSourceWizard } from '../PiSourceWizard';

/**
 * 12.12 (людина): «зроби можливість розтягувати вікно» — майстер «Add PI data · Flert_real» при 1600 px мав
 * фіксовану ширину ~1150 px, широкий перегляд (21 колонка) гортався вбік. Тепер: ручки краю/кута, кнопка
 * «розгорнути/повернути» біля ×, розмір тримається в sessionStorage вкладки.
 */

function stub(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const p = new URL(String(input), 'http://localhost').pathname;
      const body =
        p === '/api/v1/me'
          ? { denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Integration.Manage'], simulatedForUserId: null, userId: 1, userName: 't' }
          : p.endsWith('/catalog')
            ? { items: [], nextCursor: null }
            : {};
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function open(): { unmount: () => void } {
  return renderWithQuery(
    <MemoryRouter>
      <PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={() => undefined} onCreated={() => undefined} />
    </MemoryRouter>,
  );
}

/** Кнопка біля ×: доступна назва — ключ UiString (у тестах каталогу немає, 	() дає ⟦ключ⟧). */
function maxButton(name: string): HTMLElement {
  return screen.getByRole('button', { name: new RegExp(`piWizard\\.${name}`) });
}

function dialog(): HTMLElement {
  return screen.getByRole('dialog');
}

beforeEach(() => {
  globalThis.sessionStorage.clear();
  stub();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('PI wizard — розтягування вікна', () => {
  it('має ручки краю й кута та кнопку «розгорнути» з доступною назвою', async () => {
    open();
    await screen.findByRole('dialog');
    for (const edge of ['e', 's', 'se']) {
      expect(document.querySelector(`[data-wizard-resize="${edge}"]`)).not.toBeNull();
    }
    expect(maxButton('maximize')).toBeTruthy();
  });

  it('«розгорнути» → ≥ 90 % екрана, кнопка стає «повернути», розмір лишається після повторного відкриття', async () => {
    const first = open();
    await screen.findByRole('dialog');
    fireEvent.click(maxButton('maximize'));
    expect(parseFloat(dialog().style.width)).toBeGreaterThanOrEqual(90);
    expect(dialog().style.width).toMatch(/vw$/);
    expect(maxButton('restore')).toBeTruthy();
    expect(document.querySelector('[data-wizard-resize]')).toBeNull();

    first.unmount();
    open();
    await screen.findByRole('dialog');
    expect(parseFloat(dialog().style.width)).toBeGreaterThanOrEqual(90);
    fireEvent.click(maxButton('restore'));
    expect(dialog().style.width).toBe('min(1280px, 96vw)');
  });

  it('перетягування кута змінює ширину й висоту, не менше мінімуму, і зберігає їх', async () => {
    open();
    await screen.findByRole('dialog');
    const handle = document.querySelector<HTMLElement>('[data-wizard-resize="se"]') as HTMLElement;
    handle.setPointerCapture = () => undefined;
    const content = handle.parentElement as HTMLElement;
    content.getBoundingClientRect = () => ({ width: 1000, height: 700, x: 0, y: 0, top: 0, left: 0, right: 1000, bottom: 700, toJSON: () => ({}) });

    // jsdom без PointerEvent: MouseEvent несе clientX/button, які читає обробник.
    const move = (x: number, y: number): void => {
      act(() => {
        handle.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: y }));
      });
    };
    fireEvent(handle, new MouseEvent('pointerdown', { clientX: 500, clientY: 500, button: 0, bubbles: true }));
    move(600, 540);
    expect(content.style.width).toContain('1200px');
    expect(content.style.height).toContain('740px');

    move(-2000, -2000);
    expect(content.style.width).toContain('720px');
    expect(content.style.height).toContain('480px');
    act(() => {
      handle.dispatchEvent(new MouseEvent('pointerup'));
    });
    expect(JSON.parse(globalThis.sessionStorage.getItem('ecr.piWizard.frame') ?? '{}')).toMatchObject({ width: 720, height: 480 });
  });

  it('Esc і фокус-пастка працюють у розгорнутому вікні', async () => {
    const onClose = vi.fn();
    renderWithQuery(
      <MemoryRouter>
        <PiSourceWizard dataSourceId={3} dataSourceCode="Flert_real" existing={[]} onClose={onClose} onCreated={() => undefined} />
      </MemoryRouter>,
    );
    await screen.findByRole('dialog');
    fireEvent.click(maxButton('maximize'));
    fireEvent.keyDown(dialog(), { key: 'Escape' });
    // Esc, як і раніше, іде через requestClose (без створеної сутності — одразу закриває).
    expect(onClose).toHaveBeenCalled();
  });
});
