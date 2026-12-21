import { useState } from 'react';
import { describe, expect, it } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { useMatrixSpec } from '../useMatrixSpec';

/**
 * Dataset editor: after Delete or join removal the matrix had to be drawn with the OLD description (the deferred value) and
 * catch up with a ~0.5 s delay. The test records the first render after the change: a one-off action gives a fresh description at once.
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
