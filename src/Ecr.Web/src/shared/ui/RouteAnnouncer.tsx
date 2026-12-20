import { useEffect, useState, type JSX } from 'react';
import { VisuallyHidden } from '@mantine/core';

type Listener = (title: string) => void;

const listeners = new Set<Listener>();
let last = '';

/**
 * Announces a route change (`FV-14.19`).
 *
 * ⛔ Called from the page, not from the router. The router knows the path
 * (`/admin/template-versions/42`), while the user needs the screen name
 * in the language they work in; a screen reader that pronounces a URL is worse than silence.
 *
 * ⚠ `last` — memory ABOUT THE CONTENT OF THE LIVE REGION, not about application history:
 * deduplication exists only because writing the same text into an already existing
 * region is not voiced by the screen reader. So it is truthful exactly as long as that region
 * is alive (see `RouteAnnouncer` below).
 */
export function announceRoute(title: string): void {
  if (title === last) return;

  last = title;
  for (const listener of listeners) listener(title);
}

/**
 * Announcement region for the screen reader.
 *
 * ⛔ One for the whole application and **lives permanently**. A region that appears
 * together with its text is not voiced: the screen reader announces changes inside an already
 * existing region, not the appearance of a new node.
 *
 * ⚠ `polite`, not `assertive`: a transition is not an emergency, and it must not interrupt the current
 * reading.
 */
export function RouteAnnouncer(): JSX.Element {
  const [message, setMessage] = useState('');

  useEffect(() => {
    listeners.add(setMessage);

    return () => {
      listeners.delete(setMessage);

      /*
       * ⛔ A removed announcement region also resets the memory of its content. Without this
       * `last` would outlive the region itself: a new copy mounts with an EMPTY
       * `message`, and `announceRoute` with the same title would silently exit
       * via deduplication — and the screen the user landed on would
       * not be announced at all. Deduplicating against text that is no longer in the live
       * region is not a saving, it is a lost announcement.
       *
       * ⚠ This is not a test convenience: in the application it is likewise switched off by
       * the StrictMode cycle «effect → cleanup → effect» and any
       * remount of the root (a language/theme change with a new `key`). That
       * it was tests (`ChangePasswordPage.pageHeader`,
       * `RouteGuard.a11yFocus`) that stumbled on this is a consequence, not the cause.
       */
      if (listeners.size === 0) last = '';
    };
  }, []);

  return (
    <VisuallyHidden role="status" aria-live="polite" aria-atomic="true">
      {message}
    </VisuallyHidden>
  );
}
