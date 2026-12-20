/**
 * Palette of a user cell colour (L4): this is the DATA of a choice, not interface
 * colours, so the literals live here, in the theme catalogue, not in components.
 */

// As in Excel: a theme row, five rows of shades, standard colours.

const ThemeBase = [
  '#ffffff', '#000000', '#e7e6e6', '#44546a', '#4472c4',
  '#ed7d31', '#a5a5a5', '#ffc000', '#5b9bd5', '#70ad47',
] as const;

export const StandardColours = [
  '#c00000', '#ff0000', '#ffc000', '#ffff00', '#92d050',
  '#00b050', '#00b0f0', '#0070c0', '#002060', '#7030a0',
] as const;

/** Blending with white (`amount` > 0) or black (< 0), like Excel theme shades. */
function shade(hex: string, amount: number): string {
  const mix = amount >= 0 ? 255 : 0;
  const k = Math.abs(amount);
  const part = (shift: number): string =>
    Math.round(((Number.parseInt(hex.slice(1), 16) >> shift) & 0xff) * (1 - k) + mix * k)
      .toString(16)
      .padStart(2, '0');

  return `#${part(16)}${part(8)}${part(0)}`;
}

/** Shade rows under the theme row: lighter by 80/60/40 %, darker by 25/50 %. */
export const ThemeShades: readonly (readonly string[])[] = [0.8, 0.6, 0.4, -0.25, -0.5].map((amount) =>
  ThemeBase.map((hex) => shade(hex, amount)),
);

export const ThemeColours: readonly string[] = ThemeBase;

export function isHexColour(value: string): boolean {
  return /^#[0-9a-f]{6}$/.test(value);
}

/** CL-23: a stable id of the colour name (catalogue key grid.cellColor.name.<id>); hex literals live only here. */
export type ColourNameId =
  | 'white' | 'black' | 'lightGray' | 'blueGray' | 'blue' | 'orangeHue' | 'gray' | 'amber' | 'skyBlue' | 'mediumGreen'
  | 'darkRed' | 'redHue' | 'yellow' | 'lightGreen' | 'green' | 'cyan' | 'strongBlue' | 'darkBlue' | 'purple';

const ColourNameIds: Readonly<Record<string, ColourNameId>> = {
  '#ffffff': 'white', '#000000': 'black', '#e7e6e6': 'lightGray', '#44546a': 'blueGray', '#4472c4': 'blue',
  '#ed7d31': 'orangeHue', '#a5a5a5': 'gray', '#ffc000': 'amber', '#5b9bd5': 'skyBlue', '#70ad47': 'mediumGreen',
  '#c00000': 'darkRed', '#ff0000': 'redHue', '#ffff00': 'yellow', '#92d050': 'lightGreen', '#00b050': 'green',
  '#00b0f0': 'cyan', '#0070c0': 'strongBlue', '#002060': 'darkBlue', '#7030a0': 'purple',
};

/** Id of the base palette colour name; null - a hex outside the palette (we do not invent names). */
export function colourNameId(hex: string): ColourNameId | null {
  return ColourNameIds[hex] ?? null;
}
