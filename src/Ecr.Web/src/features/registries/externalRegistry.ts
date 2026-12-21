import type { RegistryDefDto } from '@/api/types';
import { SystemRegistryRole, systemRegistryCode, type SystemRegistryCodes } from './systemRegistryCodes';

/**
 * D-211: entries of a registry with the `External` master source are not changed by hand —
 * the master is AF, data comes by sync. The server refuses `409 ECR-REG-0409`
 * (`externalSource`); the UI does not offer an action that will surely fail.
 * `Hybrid` and `Local` — are edited.
 */
export function isExternalRegistry(registry: Pick<RegistryDefDto, 'sourceKind'> | undefined): boolean {
  return registry?.sourceKind === 'External';
}

/** Roles of gas composition registries (the server — `FlertCompositionSchema.PageOwnedRoles`). */
const GasCompositionRoles = [SystemRegistryRole.GasStream, SystemRegistryRole.GasCase, SystemRegistryRole.GasComposition] as const;

/**
 * Gas composition registries (D-NEW; the server — `ExternalRegistryGuard.IsGasCompositionRegistry`): they are written only by the "Gas composition" page
 * (version timeline, closed periods, Σ). The general editor shows them read-only, with a link there; before the import from FLERT or
 * the first stream they do not exist at all — a neutral state, not a red "not found" and "New entry".
 *
 * ✎ no-hardcode-templates PR9: by the codes the server gives for roles (`useSystemRegistryCodes`), not by codes in code; case-
 * insensitive, as on the server. Codes not loaded yet — `false`.
 */
export function isGasCompositionRegistryCode(code: string, codes: SystemRegistryCodes | undefined): boolean {
  return GasCompositionRoles.some((role) => systemRegistryCode(codes, role)?.toUpperCase() === code.toUpperCase());
}
