import type { JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { applyTextSize, setTextSize, useTextSize, type TextSize } from '@/shared/theme/textSize';

/** Видимі підписи кнопок: рівно «A / A+ / A++» (однакові в усіх мовах). */
const Marks: Record<TextSize, string> = { normal: 'A', large: 'A+', xlarge: 'A++' };

/** Англійські запасні підписи для екрана входу: ключі каталогу області «private» там недоступні. */
const PublicNames: Record<TextSize, string> = {
  normal: 'Text size: standard',
  large: 'Text size: large',
  xlarge: 'Text size: extra large',
};

const Order: readonly TextSize[] = ['normal', 'large', 'xlarge'];

/**
 * Перемикач розміру тексту «A / A+ / A++» поруч із мовою (`ux-inspector-textsize-required` AC-1).
 *
 * ⚠ Три кнопки з `aria-pressed`, а не випадний список: людина зі слабким зором має бачити всі
 * три варіанти одразу. Підписи для читалки — повні слова (`aria-label`), видимий текст — A/A+/A++.
 * `publicScope` — екран входу: каталог `private` ще недоступний, тож підписи — літерали.
 */
export function TextSizeSwitcher({ publicScope = false }: { publicScope?: boolean }): JSX.Element {
  const current = useTextSize();

  const name = (size: TextSize): string => {
    if (publicScope) return PublicNames[size];

    return t(size === 'normal' ? 'profile.textSizeNormal' : size === 'large' ? 'profile.textSizeLarge' : 'profile.textSizeXLarge');
  };

  function choose(size: TextSize): void {
    if (size === current) return;
    setTextSize(size);
    applyTextSize(size);
  }

  return (
    <div data-testid="text-size-switcher">
      {!publicScope && (
        <Text size="xs" c="dimmed" mb="xs" id="ecr-text-size-label">
          {t('profile.textSize')}
        </Text>
      )}

      <Group
        gap="xs"
        wrap="nowrap"
        role="group"
        aria-labelledby={publicScope ? undefined : 'ecr-text-size-label'}
        aria-label={publicScope ? 'Text size' : undefined}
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
