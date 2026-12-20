import { describe, it, expect } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { RouteAnnouncer, announceRoute } from '@/shared/ui/RouteAnnouncer';

/**
 * `announceRoute` deduplicates announcements by text in the module variable
 * `last` — otherwise a repeated write of the same string into an already existing
 * `aria-live` region is simply not voiced by the screen reader.
 *
 * ⛔ This memory is truthful exactly as long as the region itself is alive. When
 * `RouteAnnouncer` is unmounted, the new copy mounts with an EMPTY `message` —
 * and a `last` that outlived its region would make `announceRoute` silently exit
 * through deduplication against text that is no longer in the DOM. A screen reader user
 * in that case lands on the screen with no announcement at all.
 *
 * ⚠ Where this happens in the app: the StrictMode «effect → cleanup → effect» cycle
 * and any remount of the root (for example, a language change with a new `key`).
 * The first to run into this were the tests
 * (`ChangePasswordPage.pageHeader.test.tsx`, `RouteGuard.a11yFocus.test.tsx`),
 * which had to adapt their order and even the split into
 * files to `last`; this is a consequence of the defect, not its cause.
 */
function show(): ReturnType<typeof render> {
  return render(
    <MantineProvider>
      <RouteAnnouncer />
    </MantineProvider>,
  );
}

const Title = 'Зміна пароля';

describe("RouteAnnouncer: пам'ять про вміст живої області", () => {
  it('однаковий заголовок оголошується знову після перемонтування області', () => {
    const first = show();
    act(() => {
      announceRoute(Title);
    });
    expect(screen.getByRole('status').textContent).toBe(Title);

    first.unmount();

    // ⛔ Mutation proof: remove `if (listeners.size === 0) last = '';` in
    // `RouteAnnouncer.tsx` — and an empty string will remain here, because `last` still
    // equals `Title`, although the region with that text has already been removed.
    show();
    act(() => {
      announceRoute(Title);
    });
    expect(screen.getByRole('status').textContent).toBe(Title);
  });

  it('область оголошень — polite і атомарна, і живе постійно', () => {
    show();

    const live = screen.getByRole('status');
    expect(live.getAttribute('aria-live')).toBe('polite');
    expect(live.getAttribute('aria-atomic')).toBe('true');

    // ⚠ An empty region is present BEFORE the first announcement: the screen reader voices
    // a change inside an already existing region, not the appearance of a new node.
    expect(live.textContent).toBe('');
  });
});
