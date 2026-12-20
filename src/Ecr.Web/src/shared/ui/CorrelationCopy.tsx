import type { JSX } from 'react';
import { Button, CopyButton, Group } from '@mantine/core';

/**
 * The «copy correlation» button - **a separate module precisely for the budget**
 * (`D-132`: 250 KB gzip per route).
 *
 * ⛔ `CopyButton` (and `useClipboard` under it) is used nowhere else in the app
 * - verified with `git grep -n "CopyButton" -- src/Ecr.Web/src`.
 * Placed statically in `AsyncBoundary`, it landed in all 24 route chunks,
 * because the state boundary sits on every page: measured +0.4 KB gzip for every
 * route (`TemplateVersionPage` 250.4 → 250.8). Everyone paid; it is needed
 * exactly when (a) the request failed and (b) the caller passed the button label.
 *
 * ⚠ `export default` is a requirement of `React.lazy()`, not a file style.
 */
export default function CorrelationCopy({
  value,
  label,
}: {
  readonly value: string;
  readonly label: string;
}): JSX.Element {
  return (
    <Group gap="xs">
      <CopyButton value={value}>
        {({ copy }) => (
          <Button variant="default" onClick={copy}>
            {label}
          </Button>
        )}
      </CopyButton>
    </Group>
  );
}
