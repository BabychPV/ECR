import { afterEach, describe, expect, it, vi } from 'vitest';
import { notifications } from '@mantine/notifications';
import { showWarning } from '../notify';

describe('showWarning', () => {
  afterEach(() => { vi.restoreAllMocks(); });

  it('about lost work stays until it is closed, once however often it happens; any other goes by itself', () => {
    const show = vi.spyOn(notifications, 'show').mockReturnValue('id');
    showWarning('lost', 'typed');
    expect(show).toHaveBeenLastCalledWith(expect.objectContaining({ message: 'lost', id: 'typed', autoClose: false }));
    showWarning('other');
    expect(show.mock.lastCall?.[0]).not.toHaveProperty('autoClose');
    expect(show.mock.lastCall?.[0]).not.toHaveProperty('id');
  });
});
