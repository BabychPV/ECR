# Примітки до оновлення: FLERT — термоокислювач, кислі потоки (`FLERT_TOX_SG`, `FLERT_TOX_SG_M`)

Схема бази ECR не змінюється. Нових об'єктів БД, ендпоінтів і текстів інтерфейсу немає.

## Що потрібно від DBA (до провізії `flert-provision`)

Логіну джерела FLERT (`ecr_flert_reader`) у базі старої системи — право читання таблиці термоокислювача (лише SELECT):

```sql
GRANT SELECT ON OBJECT::[dbo].[AF_Air_HSE_Thermaloxidizer] TO [ecr_flert_reader];
```

Повний перелік прав логіну — `docs/build/11-install-guide.md` п. 2.9 і `docs/admin/operations-runbook.md`. Без цього права
прогін суб'єктів `FLERT_TOX_SG` / `FLERT_TOX_SG_M` падає на читанні джерела; решта суб'єктів FLERT не зачеплена.

## Що з'явилося

Два суб'єкти розрахунку (день і місяць) для кислих потоків термоокислювача: рядок = день (місяць) × потяг × режим × тип
SOR/EOR × потік колонки. Формули — AF_Formulas `HSE_TO_SG_*` (MInfo `Thermaloxidizer`); результати звірено зі старою
системою (`CalcResult_FlaringThermaloxidizer[Daily]`, IsSour = 1). Паливний газ (TOX_FG) і агрегат (TOX_AGR) — наступними
оновленнями.
