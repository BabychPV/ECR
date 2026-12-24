import { expect, it, vi } from 'vitest';
import { attachLater } from '../attachLater';

it('installs when the part comes and removes with the table; a table closed before gets nothing', async () => {
  const remove = vi.fn();
  const install = vi.fn(() => remove);
  const detach = attachLater(Promise.resolve('piece'), install);
  await vi.waitFor(() => expect(install).toHaveBeenCalledExactlyOnceWith('piece'));
  detach();
  expect(remove).toHaveBeenCalledTimes(1);

  attachLater(Promise.resolve('late'), install)();
  await Promise.resolve();
  await Promise.resolve();
  expect(install).toHaveBeenCalledTimes(1);

  attachLater(Promise.reject(new Error('offline')), install)();
});
