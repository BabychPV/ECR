import { t } from '@/shared/i18n';

/**
 * Human name of a dimension by its code (`UI RC9`, P3: in ru/kk the "Dimension" column showed English codes).
 *
 * ⚠ Each key is a LITERAL in its own branch: the catalog guard (`EndpointCoverageTests`) reads `t('…')` from the text, and
 * a key composed from the dimension code would stay invisible to it. A code that is not in the list (the server added
 * a dimension) is shown as is — more honest than `⟦units.dim.…⟧`.
 *
 * ⚠ The filter, search and sort values stay the CODE: only the label changes with the interface language.
 */
export function dimensionLabel(code: string): string {
  switch (code) {
    case 'Mass':
      return t('units.dim.Mass');
    case 'Volume':
      return t('units.dim.Volume');
    case 'Energy':
      return t('units.dim.Energy');
    case 'Time':
      return t('units.dim.Time');
    case 'Temperature':
      return t('units.dim.Temperature');
    case 'Amount':
      return t('units.dim.Amount');
    case 'Dimensionless':
      return t('units.dim.Dimensionless');
    case 'MassFlow':
      return t('units.dim.MassFlow');
    case 'MassPerMass':
      return t('units.dim.MassPerMass');
    case 'MassPerEnergy':
      return t('units.dim.MassPerEnergy');
    case 'MassPerVolume':
      return t('units.dim.MassPerVolume');
    case 'StdVolume':
      return t('units.dim.StdVolume');
    case 'StdVolumeFlow':
      return t('units.dim.StdVolumeFlow');
    case 'Velocity':
      return t('units.dim.Velocity');
    case 'Area':
      return t('units.dim.Area');
    case 'MassPerStdVolume':
      return t('units.dim.MassPerStdVolume');
    case 'EnergyPerStdVolume':
      return t('units.dim.EnergyPerStdVolume');
    case 'EnergyPerMass':
      return t('units.dim.EnergyPerMass');
    case 'MassPerAmount':
      return t('units.dim.MassPerAmount');
    case 'VolumeFlow':
      return t('units.dim.VolumeFlow');
    case 'Power':
      return t('units.dim.Power');
    case 'Frequency':
      return t('units.dim.Frequency');
    case 'Pressure':
      return t('units.dim.Pressure');
    default:
      return code;
  }
}
