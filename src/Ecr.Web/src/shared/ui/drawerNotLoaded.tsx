import type { JSX } from 'react';
import { FloatingNotLoaded, type NotLoadedProps } from './lazyPart';
import { useUrlState } from './useUrlState';

/** For a drawer opened by the address (`DetailDrawer`): «Close» takes it out of the address, as the drawer itself does. */
export function DrawerNotLoaded({ onRetry, part }: NotLoadedProps<object>): JSX.Element {
  const [, setPanel] = useUrlState('panel');
  const { onClose } = part as { readonly onClose?: () => void };

  return (
    <FloatingNotLoaded
      onRetry={onRetry}
      onClose={() => {
        setPanel(null);
        onClose?.();
      }}
    />
  );
}
