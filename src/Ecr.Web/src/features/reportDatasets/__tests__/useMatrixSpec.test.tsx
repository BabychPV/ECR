import { useState } from 'react';
import { describe, expect, it } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { useMatrixSpec } from '../useMatrixSpec';

/**
 * Редактор набору: після Delete чи зняття приєднання матриця мала малюватись зі СТАРИМ описом (відкладене значення) і
 * наздоганяти з запізненням ~0,5 с. Тест фіксує перше малювання після зміни: разова дія дає свіжий опис одразу.
 */
function setup(): { readonly seen: string[]; readonly api: { current: { change: (v: string, urgent: boolean) => void } } } {
  const seen: string[] = [];
  const api = { current: { change: (_v: string, _urgent: boolean): void => undefined } };
  renderHook(() => {
    const [spec, setSpec] = useState('v0');
    const { matrixSpec, markUrgent } = useMatrixSpec(spec);
    seen.push(`${spec}>${matrixSpec}`);
    api.current.change = (value, urgent) => {
      if (urgent) {
        markUrgent();
      }

      setSpec(value);
    };
  });
  return { seen, api };
}

describe('useMatrixSpec', () => {
  it('разова дія малює матрицю зі свіжим описом уже в першому малюванні', () => {
    const { seen, api } = setup();
    seen.length = 0;

    act(() => api.current.change('v1', true));

    expect(seen[0]).toBe('v1>v1');
    expect(seen.at(-1)).toBe('v1>v1');
  });

  it('набір тексту лишає матрицю на відкладеному описі, і після Delete вона знову відкладена', () => {
    const { seen, api } = setup();
    act(() => api.current.change('v1', true));
    seen.length = 0;

    act(() => api.current.change('v2', false));

    expect(seen[0]).toBe('v2>v1');
    expect(seen.at(-1)).toBe('v2>v2');
  });
});
