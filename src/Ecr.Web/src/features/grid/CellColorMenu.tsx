import { useRef, useState, type JSX } from "react";
import { Button, Popover } from "@mantine/core";
import { t } from "@/shared/i18n";
import "./cellColorMenu.css";
import { colourNameId } from "@/shared/theme/cellPalette";
import {
  isHexColour,
  StandardColours,
  StyleScopes,
  ThemeColours,
  ThemeShades,
  type StyleScope,
} from "./userCellStyle";

/**
 * "Fill" and "Text colour" in the grid toolbar (L4) - a palette like Excel's: a theme
 * row with shades, standard colours, "More colours" and reset ("No
 * fill" / "Automatic").
 *
 * The menu only PICKS a colour; whom to apply it to and whether there is a right - the grid decides
 * (`disabled`/`disabledHint`). Each swatch is a button with `aria-label` = hex, i.e. the
 * colour is available as text too, not just as a patch.
 */
export type ColourTarget = "fill" | "text";

interface Props {
  readonly onApply: (target: ColourTarget, hex: string | null) => void;
  readonly disabled: boolean;
  readonly disabledHint: string | null;
  /** Machine reason for unavailability (`readOnly` - sheet closed/no right, `noSelection`). */
  readonly disabledReason?: string;
  /** Unavailability status line for a person reading from the screen. */
  readonly pending?: boolean;
  /** Scope: selection / whole row / whole column / whole table. */
  readonly scope?: StyleScope;
  readonly onScopeChange?: (scope: StyleScope) => void;
}

/** Literals, not `t(`…${value}`)`: the `EndpointCoverageTests` guard sees only literal keys. */
function scopeLabels(): Record<StyleScope, string> {
  return {
    selection: t("grid.cellColor.scope.selection"),
    row: t("grid.cellColor.scope.row"),
    column: t("grid.cellColor.scope.column"),
    table: t("grid.cellColor.scope.table"),
  };
}

export function CellColorMenu({
  onApply,
  disabled,
  disabledHint,
  disabledReason,
  pending = false,
  scope = "selection",
  onScopeChange,
}: Props): JSX.Element {
  return (
    <div
      className="ecr-cell-color-menu"
      role="group"
      aria-label={t("grid.cellColor.group")}
      data-testid="cell-color-menu"
    >
      {onScopeChange === undefined ? null : (
        <select
          className="ecr-cell-color-scope"
          aria-label={t("grid.cellColor.scopeLabel")}
          data-testid="cell-color-scope"
          value={scope}
          onChange={(event) => onScopeChange(event.target.value as StyleScope)}
        >
          {StyleScopes.map((value) => (
            <option key={value} value={value}>
              {scopeLabels()[value]}
            </option>
          ))}
        </select>
      )}
      <ColourButton
        target="fill"
        onApply={onApply}
        disabled={disabled}
        hint={disabledHint}
        reason={disabledReason}
        pending={pending}
      />
      <ColourButton
        target="text"
        onApply={onApply}
        disabled={disabled}
        hint={disabledHint}
        reason={disabledReason}
        pending={pending}
      />
    </div>
  );
}

function ColourButton({
  target,
  onApply,
  disabled,
  hint,
  reason,
  pending,
}: {
  target: ColourTarget;
  onApply: Props["onApply"];
  disabled: boolean;
  hint: string | null;
  reason: Props["disabledReason"];
  pending: boolean;
}): JSX.Element {
  const [opened, setOpened] = useState(false);
  const custom = useRef<HTMLInputElement | null>(null);
  const label = t(
    target === "fill" ? "grid.cellColor.fill" : "grid.cellColor.text",
  );
  const resetLabel = t(
    target === "fill" ? "grid.cellColor.noFill" : "grid.cellColor.autoText",
  );

  const choose = (hex: string | null): void => {
    setOpened(false);
    onApply(target, hex);
  };

  return (
    <>
      <Popover
        opened={opened && !disabled}
        onChange={setOpened}
        position="bottom-start"
        withArrow
        shadow="md"
      >
        <Popover.Target>
          <Button
            variant="default"
            // ⛔ Not native `disabled`: the button stays REACHABLE by keyboard, and the reason is read through
            // `aria-describedby`; a click in the unavailable state does nothing.
            data-disabled={disabled || pending}
            title={disabled && hint !== null ? hint : undefined}
            aria-describedby={
              disabled && hint !== null ? `cell-color-${target}-why` : undefined
            }
            aria-disabled={disabled || pending || undefined}
            data-disabled-reason={disabled ? reason : undefined}
            aria-haspopup="dialog"
            aria-expanded={opened && !disabled}
            data-testid={`cell-color-${target}`}
            onClick={() => {
              if (!disabled && !pending) setOpened((value) => !value);
            }}
          >
            {label}
          </Button>
        </Popover.Target>
        <Popover.Dropdown
          className="ecr-cell-color-dropdown"
          aria-label={label}
        >
          <button
            type="button"
            className="ecr-cell-color-reset"
            data-testid={`cell-color-${target}-reset`}
            onClick={() => choose(null)}
          >
            {resetLabel}
          </button>

          <div
            className="ecr-cell-color-grid"
            role="group"
            aria-label={t("grid.cellColor.theme")}
          >
            {ThemeColours.map((hex) => (
              <Swatch key={hex} hex={hex} name={colourName(hex)} onChoose={choose} />
            ))}
          </div>
          {ThemeShades.map((row, index) => (
            <div
              key={index}
              className="ecr-cell-color-grid ecr-cell-color-shades"
            >
              {row.map((hex, column) => (
                <Swatch
                  key={hex}
                  hex={hex}
                  name={shadeName(ThemeColours[column], index)}
                  onChoose={choose}
                />
              ))}
            </div>
          ))}

          <div className="ecr-cell-color-caption">
            {t("grid.cellColor.standard")}
          </div>
          <div
            className="ecr-cell-color-grid"
            role="group"
            aria-label={t("grid.cellColor.standard")}
          >
            {StandardColours.map((hex) => (
              <Swatch key={hex} hex={hex} name={colourName(hex)} onChoose={choose} />
            ))}
          </div>

          <button
            type="button"
            className="ecr-cell-color-reset"
            onClick={() => custom.current?.click()}
          >
            {t("grid.cellColor.more")}
          </button>
          <input
            ref={custom}
            type="color"
            className="ecr-cell-color-native"
            tabIndex={-1}
            aria-label={t("grid.cellColor.more")}
            data-testid={`cell-color-${target}-custom`}
            onChange={(event) => {
              const hex = event.target.value.toLowerCase();
              if (isHexColour(hex)) choose(hex);
            }}
          />
        </Popover.Dropdown>
      </Popover>
      {disabled && hint !== null ? (
        <span id={`cell-color-${target}-why`} className="ecr-cell-color-why">
          {hint}
        </span>
      ) : null}
    </>
  );
}

/**
 * CL-23 (B-9): human name of a colour for the screen reader. Literals, not `t(`…${hex}`)` (guard
 * `EndpointCoverageTests`). Unknown hex (the palette grew) -> `null`: the swatch stays
 * with a single `aria-label` = hex, not with an invented name.
 */
function colourName(hex: string): string | null {
  switch (colourNameId(hex)) {
    case "white": return t("grid.cellColor.name.white");
    case "black": return t("grid.cellColor.name.black");
    case "lightGray": return t("grid.cellColor.name.lightGray");
    case "blueGray": return t("grid.cellColor.name.blueGray");
    case "blue": return t("grid.cellColor.name.blue");
    case "orangeHue": return t("grid.cellColor.name.orangeHue");
    case "gray": return t("grid.cellColor.name.gray");
    case "amber": return t("grid.cellColor.name.amber");
    case "skyBlue": return t("grid.cellColor.name.skyBlue");
    case "mediumGreen": return t("grid.cellColor.name.mediumGreen");
    case "darkRed": return t("grid.cellColor.name.darkRed");
    case "redHue": return t("grid.cellColor.name.redHue");
    case "yellow": return t("grid.cellColor.name.yellow");
    case "lightGreen": return t("grid.cellColor.name.lightGreen");
    case "green": return t("grid.cellColor.name.green");
    case "cyan": return t("grid.cellColor.name.cyan");
    case "strongBlue": return t("grid.cellColor.name.strongBlue");
    case "darkBlue": return t("grid.cellColor.name.darkBlue");
    case "purple": return t("grid.cellColor.name.purple");
    default: return null;
  }
}
/** Theme shade: "base, lighter by 80 %" - the row order is the same as in `ThemeShades`. */
function shadeName(base: string | undefined, row: number): string | null {
  const name = base === undefined ? null : colourName(base);
  if (name === null) return null;
  const shades = [
    t("grid.cellColor.shade.lighter80"),
    t("grid.cellColor.shade.lighter60"),
    t("grid.cellColor.shade.lighter40"),
    t("grid.cellColor.shade.darker25"),
    t("grid.cellColor.shade.darker50"),
  ];
  const shade = shades[row];
  return shade === undefined ? name : t("grid.cellColor.shadeName", { name, shade });
}

function Swatch({
  hex,
  name,
  onChoose,
}: {
  hex: string;
  /** Human name for the screen reader; `aria-label` stays hex (e2e and tests look up the swatch by it). */
  name: string | null;
  onChoose: (hex: string) => void;
}): JSX.Element {
  return (
    <button
      type="button"
      className="ecr-cell-color-swatch"
      // ⚠ The swatch colour is selection data, not theme: set directly, not via a `style` prop (FR-14.11).
      ref={(node) => node?.style.setProperty("background-color", hex)}
      aria-label={hex}
      // CL-23: the name (accessible name) = hex, as before; the colour name is a description, so
      // `getByRole('button', { name: '#c00000' })` in e2e does not break.
      {...(name === null ? {} : { "aria-description": name })}
      title={name === null ? hex : `${name} ${hex}`}
      data-hex={hex}
      onClick={() => onChoose(hex)}
    />
  );
}
