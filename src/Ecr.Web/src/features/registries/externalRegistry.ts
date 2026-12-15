import type { RegistryDefDto } from '@/api/types';
import { SystemRegistryRole, systemRegistryCode, type SystemRegistryCodes } from './systemRegistryCodes';

/**
 * D-211: записи довідника з master-джерелом `External` вручну не змінюються —
 * master AF, дані приходять синком. Сервер відмовляє `409 ECR-REG-0409`
 * (`externalSource`); інтерфейс не пропонує дії, яка напевно впаде.
 * `Hybrid` і `Local` — редагуються.
 */
export function isExternalRegistry(registry: Pick<RegistryDefDto, 'sourceKind'> | undefined): boolean {
  return registry?.sourceKind === 'External';
}

/** Ролі довідників складу газу (сервер — `FlertCompositionSchema.PageOwnedRoles`). */
const GasCompositionRoles = [SystemRegistryRole.GasStream, SystemRegistryRole.GasCase, SystemRegistryRole.GasComposition] as const;

/**
 * Довідники складу газу (D-NEW; сервер — `ExternalRegistryGuard.IsGasCompositionRegistry`): їх пише лише сторінка «Склад газу»
 * (шкала версій, замкнені періоди, Σ). Загальний редактор показує їх лише для читання, з посиланням туди; до імпорту з FLERT чи
 * першого потоку їх немає зовсім — нейтральний стан, а не червоне «не знайдено» і «New entry».
 *
 * ✎ no-hardcode-templates PR9: за кодами, які сервер дає для ролей (`useSystemRegistryCodes`), а не за кодами в коді; без огляду на
 * регістр, як на сервері. Коди ще не завантажено — `false`.
 */
export function isGasCompositionRegistryCode(code: string, codes: SystemRegistryCodes | undefined): boolean {
  return GasCompositionRoles.some((role) => systemRegistryCode(codes, role)?.toUpperCase() === code.toUpperCase());
}
