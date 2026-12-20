import { describe, it, expect } from 'vitest';
import { renderHook, act, render } from '@testing-library/react';
import type { JSX, ReactNode } from 'react';
import { MemoryRouter, RouterProvider, createMemoryRouter, useLocation } from 'react-router-dom';
import { useUrlNumber, useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';

function wrapper(initial: string) {
  return function Wrapper({ children }: { children: ReactNode }): JSX.Element {
    return <MemoryRouter initialEntries={[initial]}>{children}</MemoryRouter>;
  };
}

describe('Фільтр живе в адресі сторінки (ФВ-14.29)', () => {
  it('ФВ-14.29: початкове значення береться з адреси', () => {
    const { result } = renderHook(() => useUrlState('code'), {
      wrapper: wrapper('/admin/registries?code=EQUIP'),
    });

    // ⛔ This is exactly what "the screen can be sent to a colleague" means: the link
    // opens in the same view, rather than asking to choose something anew.
    expect(result.current[0]).toBe('EQUIP');
  });

  it('зміна значення потрапляє в адресу', () => {
    const { result } = renderHook(
      () => ({ state: useUrlState('code'), location: useLocation() }),
      { wrapper: wrapper('/admin/registries') },
    );

    act(() => {
      result.current.state[1]('SUBST');
    });

    expect(result.current.location.search).toBe('?code=SUBST');
  });

  it('порожнє значення прибирає параметр, а не лишає хвіст', () => {
    const { result } = renderHook(
      () => ({ state: useUrlState('code'), location: useLocation() }),
      { wrapper: wrapper('/admin/registries?code=EQUIP') },
    );

    act(() => {
      result.current.state[1](null);
    });

    // ⚠ A URL with empty tails accumulates them and becomes unreadable after three
    // filter changes - and it is exactly what gets sent to a colleague.
    expect(result.current.location.search).toBe('');
  });

  it('інші параметри не зачіпаються', () => {
    const { result } = renderHook(
      () => ({ state: useUrlState('code'), location: useLocation() }),
      { wrapper: wrapper('/admin/registries?code=EQUIP&tab=users') },
    );

    act(() => {
      result.current.state[1]('SUBST');
    });

    expect(result.current.location.search).toContain('tab=users');
    expect(result.current.location.search).toContain('code=SUBST');
  });

  it('числовий параметр розбирається', () => {
    const { result } = renderHook(() => useUrlNumber('periodKey'), {
      wrapper: wrapper('/?periodKey=202601'),
    });

    expect(result.current[0]).toBe(202601);
  });

  it('нечислове значення в адресі трактується як відсутнє, а не як NaN', () => {
    const { result } = renderHook(() => useUrlNumber('periodKey'), {
      wrapper: wrapper('/?periodKey=abc'),
    });

    // ⛔ The URL is edited by hand, and `?periodKey=abc` must not break the screen:
    // `NaN` in the query key would produce the request `periodKey=NaN` and a 400 from the server.
    expect(result.current[0]).toBeNull();
  });

  it('ПОРОЖНІЙ параметр (`?periodKey=`) — теж відсутній, а не нуль (§10.8)', () => {
    const { result } = renderHook(() => useUrlNumber('periodKey'), {
      wrapper: wrapper('/?periodKey='),
    });

    // ⛔ Mutation proof: `Number('')` is `0`, and it is FINITE, so
    // `Number.isFinite` let it through as a real period. The screen silently went
    // for period 0 instead of taking its default
    // (`DocumentPage.tsx`: `urlPeriod ?? currentPeriodKey()`), - and the server
    // answered "no errors" for a period that does not exist (the same
    // `A7-28`, just from another side).
    expect(result.current[0]).toBeNull();
  });

  it('пробіли замість значення — так само відсутній параметр', () => {
    const { result } = renderHook(() => useUrlNumber('periodKey'), {
      wrapper: wrapper('/?periodKey=%20%20'),
    });

    expect(result.current[0]).toBeNull();
  });
});

describe('UI-аудит, lane 3: useUrlParamsSetter — кілька параметрів одним переходом', () => {
  it('дві окремі useUrlState-сеттери в одному обробнику компонуються (обидві зміни живі)', () => {
    // ⛔ Mutation proof of the ROOT of the defect (`DocumentsPage.tsx`, the "Period" field):
    // the second setter in the same handler built the query from a snapshot of `searchParams`
    // from BEFORE the first one and rolled `periodKey` back - the URL stayed empty. Now
    // the setters build from the live URL (see `pending` in `useUrlState.ts`).
    const { result } = renderHook(
      () => ({
        period: useUrlNumber('periodKey'),
        cursor: useUrlState('cursor'),
        location: useLocation(),
      }),
      { wrapper: wrapper('/?cursor=abc') },
    );

    act(() => {
      result.current.period[1](9);
      result.current.cursor[1](null);
    });

    expect(result.current.location.search).toBe('?periodKey=9');
  });

  it('useUrlParamsSetter оновлює кілька параметрів одним переходом', () => {
    const { result } = renderHook(
      () => ({ setUrlParams: useUrlParamsSetter(), location: useLocation() }),
      { wrapper: wrapper('/?cursor=abc') },
    );

    act(() => {
      result.current.setUrlParams({ periodKey: 9, cursor: null });
    });

    expect(result.current.location.search).toBe('?periodKey=9');
  });

  it('порожнє/null значення прибирає параметр, інші лишаються', () => {
    const { result } = renderHook(
      () => ({ setUrlParams: useUrlParamsSetter(), location: useLocation() }),
      { wrapper: wrapper('/?periodKey=9&tab=roles') },
    );

    act(() => {
      result.current.setUrlParams({ periodKey: null, cursor: 'xyz' });
    });

    expect(result.current.location.search).toContain('tab=roles');
    expect(result.current.location.search).toContain('cursor=xyz');
    expect(result.current.location.search).not.toContain('periodKey');
  });
});

describe('Сеттери будують адресу від ЖИВОЇ локації, а не від знімка останнього рендеру', () => {
  // ⛔ Root: `setSearchParams((current) => …)` in react-router 7 hands `current` a snapshot of
  // `searchParams` from the hook's LAST RENDER (`useMemo` over `location.search`), not the current
  // URL. A setter called from a stale closure (a listener registered once;
  // a tree that has not re-rendered after another parameter changed) rebuilt the query from
  // the old snapshot and SILENTLY rolled back the just-changed parameter.

  it('сеттер із застарілого замикання не відкочує параметр, змінений після його рендеру', () => {
    const { result } = renderHook(
      () => ({ a: useUrlState('a'), b: useUrlState('b'), location: useLocation() }),
      { wrapper: wrapper('/x?keep=1') },
    );

    // A "before the change" closure - like a key listener registered once.
    const staleSetB = result.current.b[1];

    act(() => {
      result.current.a[1]('1');
    });
    act(() => {
      staleSetB('2');
    });

    const search = new URLSearchParams(result.current.location.search);
    expect(search.get('keep')).toBe('1');
    expect(search.get('a')).toBe('1');
    expect(search.get('b')).toBe('2');
  });

  it('useUrlParamsSetter із застарілого замикання теж не відкочує чужий параметр', () => {
    const { result } = renderHook(
      () => ({ a: useUrlState('a'), setUrlParams: useUrlParamsSetter(), location: useLocation() }),
      { wrapper: wrapper('/x') },
    );

    const staleSetParams = result.current.setUrlParams;

    act(() => {
      result.current.a[1]('1');
    });
    act(() => {
      staleSetParams({ b: 2, cursor: null });
    });

    expect(result.current.location.search).toBe('?a=1&b=2');
  });

  it('дата-роутер (як у застосунку): два сеттери поспіль до коміту рендеру — обидві зміни живі', async () => {
    let api: { setA: (v: string | null) => void; setB: (v: number | null) => void } | null = null;
    function Probe(): null {
      const [, setA] = useUrlState('a');
      const [, setB] = useUrlNumber('b');
      api = { setA, setB };
      return null;
    }
    const router = createMemoryRouter([{ path: '/x', element: <Probe /> }], {
      initialEntries: ['/x?keep=1'],
    });
    render(<RouterProvider router={router} />);

    await act(async () => {
      api?.setA('1');
      api?.setB(7);
      await Promise.resolve();
    });

    const search = new URLSearchParams(router.state.location.search);
    expect(search.get('keep')).toBe('1');
    expect(search.get('a')).toBe('1');
    expect(search.get('b')).toBe('7');
  });
});
