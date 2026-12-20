import type { JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { applyTextSize, setTextSize, useTextSize, type TextSize } from '@/shared/theme/textSize';

/** Visible button labels: exactly «A / A+ / A++» (the same in all languages). */
const Marks: Record<TextSize, string> = { normal: 'A', large: 'A+', xlarge: 'A++' };

const Order: readonly TextSize[] = ['normal', 'large', 'xlarge'];

/**
 * Text size switcher «A / A+ / A++» next to the language (`ux-inspector-textsize-required` AC-1).
 *
 * ⚠ Three buttons with `aria-pressed`, not a dropdown: a person with low vision must see all
 * three options at once. Labels for the screen reader are full words (`aria-label`), the visible text is A/A+/A++.
 */
export function TextSizeSwitcher(): JSX.Element {
  const current = useTextSize();

  const name = (size: TextSize): string => {
    return t(size === 'normal' ? 'profile.textSizeNormal' : size === 'large' ? 'profile.textSizeLarge' : 'profile.textSizeXLarge');
  };

  function choose(size: TextSize): void {
    if (size === current) return;
    setTextSize(size);
    applyTextSize(size);
  }

  return (
    <div data-testid="text-size-switcher">
      <Text size="xs" c="dimmed" mb="xs" id="ecr-text-size-label">
        {t('profile.textSize')}
      </Text>

      <Group
        gap="xs"
        wrap="nowrap"
        role="group"
        aria-labelledby="ecr-text-size-label"
      >
        {Order.map((size) => (
          <Button
            key={size}
            size="xs"
            variant={size === current ? 'filled' : 'default'}
            aria-pressed={size === current}
            aria-label={name(size)}
            title={name(size)}
            data-testid={`text-size-${size}`}
            onClick={() => {
              choose(size);
            }}
            style={{ flex: 1 }}
          >
            {Marks[size]}
          </Button>
        ))}
      </Group>
    </div>
  );
}
