import { Suspense, type JSX } from 'react';
import { Skeleton } from '@mantine/core';
import { formatDateOnly, parseDateOnly } from '@/shared/format';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * `@mantine/dates` — behind `import()` (`D-132`): a date in the parts editor is not needed by everyone who
 * opened it, and the chunk must not weigh on the route budget. The same technique as in `CollectionRunsPanel`.
 */
const DateInput = lazyPart(async () => {
  const module = await import('@/shared/dates/DateInputWithStyles');
  return { default: module.DateInput };
});

/**
 * A business date field: the value is a `yyyy-MM-dd` string, as the server returns and accepts it.
 *
 * ⛔ Not the native `type="date"` (D15-09): it takes the format from the OS, not from the product locale.
 */
export function DateOnlyInput({
  value,
  onChange,
  label,
  ariaLabel,
  disabled,
  clearable,
}: {
  readonly value: string;
  readonly onChange: (value: string) => void;
  readonly label?: string | undefined;
  readonly ariaLabel?: string | undefined;
  readonly disabled?: boolean | undefined;
  readonly clearable?: boolean | undefined;
}): JSX.Element {
  return (
    <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" width={140} />}>
      <DateInput
        size="xs"
        miw={140}
        label={label}
        aria-label={ariaLabel}
        clearable={clearable === true}
        disabled={disabled === true}
        value={parseDateOnly(value)}
        onChange={(next) => onChange(next === null ? '' : formatDateOnly(next))}
      />
    </Suspense>
  );
}
