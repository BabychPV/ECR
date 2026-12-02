# na-not-applicable (b29): нові версії методологій із реченням `when (…)`

Рішення людини 02.12 (P-1202-NA-VARIANT-2): методологія оголошує для кожного виходу категорії (пари «категорія × речовина»),
до яких він застосовний. Поза переліком вихід порожній і НЕ дає проблеми; у переліку відсутній ключ мапи коефіцієнтів —
і далі `#N/A` (StepError). Значення не змінюються: незастосовний вихід, що дав число, пише його як раніше.

| Методологія | Чинна (копія EcrLandB26A, версія id) | Нова (текст) | Виходів із `when` |
|---|---|---|---|
| ECW_C07_07 | `ECW_C07_07.V3.ecrs` (75) | `ECW_C07_07.V4.ecrs` | 22 / 22 |
| ECW_C07_08 | `ECW_C07_08.V2.ecrs` (77) | `ECW_C07_08.V3.ecrs` | 22 / 22 |
| ECW_C11_13 | `ECW_C11_13.V3.ecrs` (108) | `ECW_C11_13.V4.ecrs` | 9 / 12 |
| ECW_C12_02 | `ECW_C12_02.V3.ecrs` (112) | `ECW_C12_02.V4.ecrs` | 18 / 20 |
| ECW_C11_10 | V6 (130) | — | 0 / 6 |

- **ECW_C11_10 нової версії не має:** жоден вихід не індексує мапу категорією без ключа (`Q_ECW_C11_10_[SubstanceCategory]`
  має `"0220"`). `#N/A` LTD-A36 202612 (`gsec_XXX_type3`) іде з `DOCVALUE`/`REGFIND` (показник HSE400 речовини), не з мапи
  коефіцієнтів — це не «категорія не застосовується», варіант 2 його не закриває; окреме рішення.
- Нові тексти = чинні + лише ` when (…)` (сторож `ScriptApplicabilityParityTests`: `Strip(нова) == чинна` і конвертер
  відтворює нову побайтно); паритет значень — та сама фікстура обох текстів.
- **Публікація — лише через продукт, словом людини** (координатор): нова версія методології з цим текстом, дата чинності як у
  чинної, причина «na-not-applicable b29». Перед публікацією — перевірити, що чинна версія на живій та сама (текст = `*.V?.ecrs`
  тут); інакше перегенерувати: `Ecr.MethodologyScriptMigration applicability --in чинна.ecrs --out нова.ecrs --report звіт.md`.
- ⚠ Перелік виведено з ключів мап на момент конвертації: справжній пропущений коефіцієнт теж потрапив би у «незастосовні».
  Нижче — кожне виключення і мапа без ключа; переглянути до публікації.
## ECW_C07_07.V3.ecrs

- `ECW_EC_gsec_2732` (рядок 93), мапи: `k8_ECW_C07_07_`, `EF_2732_`
  - when: `Category in ("Kerosene")`
  - незастосовні: Base (немає в `EF_2732_`); Diesel (немає в `EF_2732_`); Fuel (немає в `EF_2732_`); Gasoline (немає в `EF_2732_`); Recovered (немає в `EF_2732_`)

- `ECW_EC_gsec_2735` (рядок 94), мапи: `k8_ECW_C07_07_`, `EF_2735_`
  - when: `Category in ("Base", "Recovered")`
  - незастосовні: Diesel (немає в `EF_2735_`); Fuel (немає в `EF_2735_`); Gasoline (немає в `EF_2735_`); Kerosene (немає в `EF_2735_`)

- `ECW_EC_gsec_2754` (рядок 95), мапи: `k8_ECW_C07_07_`, `EF_2754_`
  - when: `Category in ("Diesel", "Fuel")`
  - незастосовні: Base (немає в `EF_2754_`); Gasoline (немає в `EF_2754_`); Kerosene (немає в `EF_2754_`); Recovered (немає в `EF_2754_`)

- `ECW_EC_gsec_333` (рядок 96), мапи: `k8_ECW_C07_07_`, `EF_333_`
  - when: `Category in ("Diesel", "Fuel", "Kerosene")`
  - незастосовні: Base (немає в `EF_333_`); Gasoline (немає в `EF_333_`); Recovered (немає в `EF_333_`)

- `ECW_EC_gsec_415` (рядок 97), мапи: `k8_ECW_C07_07_`, `EF_415_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_415_`); Diesel (немає в `EF_415_`); Fuel (немає в `EF_415_`); Kerosene (немає в `EF_415_`); Recovered (немає в `EF_415_`)

- `ECW_EC_gsec_416` (рядок 98), мапи: `k8_ECW_C07_07_`, `EF_416_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_416_`); Diesel (немає в `EF_416_`); Fuel (немає в `EF_416_`); Kerosene (немає в `EF_416_`); Recovered (немає в `EF_416_`)

- `ECW_EC_gsec_501` (рядок 99), мапи: `k8_ECW_C07_07_`, `EF_501_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_501_`); Diesel (немає в `EF_501_`); Fuel (немає в `EF_501_`); Kerosene (немає в `EF_501_`); Recovered (немає в `EF_501_`)

- `ECW_EC_gsec_602` (рядок 100), мапи: `k8_ECW_C07_07_`, `EF_602_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_602_`); Diesel (немає в `EF_602_`); Fuel (немає в `EF_602_`); Kerosene (немає в `EF_602_`); Recovered (немає в `EF_602_`)

- `ECW_EC_gsec_616` (рядок 101), мапи: `k8_ECW_C07_07_`, `EF_616_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_616_`); Diesel (немає в `EF_616_`); Fuel (немає в `EF_616_`); Kerosene (немає в `EF_616_`); Recovered (немає в `EF_616_`)

- `ECW_EC_gsec_621` (рядок 102), мапи: `k8_ECW_C07_07_`, `EF_621_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_621_`); Diesel (немає в `EF_621_`); Fuel (немає в `EF_621_`); Kerosene (немає в `EF_621_`); Recovered (немає в `EF_621_`)

- `ECW_EC_gsec_627` (рядок 103), мапи: `k8_ECW_C07_07_`, `EF_627_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_627_`); Diesel (немає в `EF_627_`); Fuel (немає в `EF_627_`); Kerosene (немає в `EF_627_`); Recovered (немає в `EF_627_`)

- `ECW_EC_tons_2732` (рядок 104), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_2732_`
  - when: `Category in ("Kerosene")`
  - незастосовні: Base (немає в `EF_2732_`); Diesel (немає в `EF_2732_`); Fuel (немає в `EF_2732_`); Gasoline (немає в `EF_2732_`); Recovered (немає в `EF_2732_`)

- `ECW_EC_tons_2735` (рядок 105), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_2735_`
  - when: `Category in ("Base", "Recovered")`
  - незастосовні: Diesel (немає в `EF_2735_`); Fuel (немає в `EF_2735_`); Gasoline (немає в `EF_2735_`); Kerosene (немає в `EF_2735_`)

- `ECW_EC_tons_2754` (рядок 106), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_2754_`
  - when: `Category in ("Diesel", "Fuel")`
  - незастосовні: Base (немає в `EF_2754_`); Gasoline (немає в `EF_2754_`); Kerosene (немає в `EF_2754_`); Recovered (немає в `EF_2754_`)

- `ECW_EC_tons_333` (рядок 107), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_333_`
  - when: `Category in ("Diesel", "Fuel", "Kerosene")`
  - незастосовні: Base (немає в `EF_333_`); Gasoline (немає в `EF_333_`); Recovered (немає в `EF_333_`)

- `ECW_EC_tons_415` (рядок 108), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_415_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_415_`); Diesel (немає в `EF_415_`); Fuel (немає в `EF_415_`); Kerosene (немає в `EF_415_`); Recovered (немає в `EF_415_`)

- `ECW_EC_tons_416` (рядок 109), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_416_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_416_`); Diesel (немає в `EF_416_`); Fuel (немає в `EF_416_`); Kerosene (немає в `EF_416_`); Recovered (немає в `EF_416_`)

- `ECW_EC_tons_501` (рядок 110), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_501_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_501_`); Diesel (немає в `EF_501_`); Fuel (немає в `EF_501_`); Kerosene (немає в `EF_501_`); Recovered (немає в `EF_501_`)

- `ECW_EC_tons_602` (рядок 111), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_602_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_602_`); Diesel (немає в `EF_602_`); Fuel (немає в `EF_602_`); Kerosene (немає в `EF_602_`); Recovered (немає в `EF_602_`)

- `ECW_EC_tons_616` (рядок 112), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_616_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_616_`); Diesel (немає в `EF_616_`); Fuel (немає в `EF_616_`); Kerosene (немає в `EF_616_`); Recovered (немає в `EF_616_`)

- `ECW_EC_tons_621` (рядок 113), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_621_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_621_`); Diesel (немає в `EF_621_`); Fuel (немає в `EF_621_`); Kerosene (немає в `EF_621_`); Recovered (немає в `EF_621_`)

- `ECW_EC_tons_627` (рядок 114), мапи: `k5_ECW_C07_07_`, `k6_ECW_C07_07_`, `k7_ECW_C07_07_`, `EF_627_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Base (немає в `EF_627_`); Diesel (немає в `EF_627_`); Fuel (немає в `EF_627_`); Kerosene (немає в `EF_627_`); Recovered (немає в `EF_627_`)

## ECW_C07_08.V2.ecrs

- `ECW_EC_gsec_2732` (рядок 141), мапи: `Ground_C3_`, `Underground_C3_`, `EF_2732_`
  - when: `Category in ("Kerosene")`
  - незастосовні: Diesel (немає в `EF_2732_`); Gasoline (немає в `EF_2732_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_2735` (рядок 142), мапи: `Ground_C3_`, `Underground_C3_`, `EF_2735_`
  - when: `false`
  - незастосовні: Diesel (немає в `EF_2735_`); Gasoline (немає в `EF_2735_`); Kerosene (немає в `EF_2735_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_2754` (рядок 143), мапи: `Ground_C3_`, `Underground_C3_`, `EF_2754_`
  - when: `Category in ("Diesel")`
  - незастосовні: Gasoline (немає в `EF_2754_`); Kerosene (немає в `EF_2754_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_333` (рядок 144), мапи: `Ground_C3_`, `Underground_C3_`, `EF_333_`
  - when: `Category in ("Diesel", "Kerosene")`
  - незастосовні: Gasoline (немає в `EF_333_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_415` (рядок 145), мапи: `Ground_C3_`, `Underground_C3_`, `EF_415_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_415_`); Kerosene (немає в `EF_415_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_416` (рядок 146), мапи: `Ground_C3_`, `Underground_C3_`, `EF_416_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_416_`); Kerosene (немає в `EF_416_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_501` (рядок 147), мапи: `Ground_C3_`, `Underground_C3_`, `EF_501_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_501_`); Kerosene (немає в `EF_501_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_602` (рядок 148), мапи: `Ground_C3_`, `Underground_C3_`, `EF_602_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_602_`); Kerosene (немає в `EF_602_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_616` (рядок 149), мапи: `Ground_C3_`, `Underground_C3_`, `EF_616_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_616_`); Kerosene (немає в `EF_616_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_621` (рядок 150), мапи: `Ground_C3_`, `Underground_C3_`, `EF_621_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_621_`); Kerosene (немає в `EF_621_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_gsec_627` (рядок 151), мапи: `Ground_C3_`, `Underground_C3_`, `EF_627_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_627_`); Kerosene (немає в `EF_627_`); MineralOil (немає в `Ground_C3_`)

- `ECW_EC_tons_2732` (рядок 152), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_2732_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Kerosene")`
  - незастосовні: Diesel (немає в `EF_2732_`); Gasoline (немає в `EF_2732_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_2735` (рядок 153), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_2735_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `false`
  - незастосовні: Diesel (немає в `EF_2735_`); Gasoline (немає в `EF_2735_`); Kerosene (немає в `EF_2735_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_2754` (рядок 154), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_2754_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Diesel")`
  - незастосовні: Gasoline (немає в `EF_2754_`); Kerosene (немає в `EF_2754_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_333` (рядок 155), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_333_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Diesel", "Kerosene")`
  - незастосовні: Gasoline (немає в `EF_333_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_415` (рядок 156), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_415_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_415_`); Kerosene (немає в `EF_415_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_416` (рядок 157), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_416_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_416_`); Kerosene (немає в `EF_416_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_501` (рядок 158), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_501_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_501_`); Kerosene (немає в `EF_501_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_602` (рядок 159), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_602_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_602_`); Kerosene (немає в `EF_602_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_616` (рядок 160), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_616_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_616_`); Kerosene (немає в `EF_616_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_621` (рядок 161), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_621_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_621_`); Kerosene (немає в `EF_621_`); MineralOil (немає в `Ground_C1_`)

- `ECW_EC_tons_627` (рядок 162), мапи: `Ground_C1_`, `Underground_C1_`, `Density_ECW_C07_08_`, `Ground_C2_`, `Underground_C2_`, `EF_627_`, `EFspill_ECW_C07_08_`, `Loading_C1_`, `Loading_C2_`
  - when: `Category in ("Gasoline")`
  - незастосовні: Diesel (немає в `EF_627_`); Kerosene (немає в `EF_627_`); MineralOil (немає в `Ground_C1_`)

## ECW_C11_13.V3.ecrs

- `ECW_EC_gsec_1078` (рядок 224), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k1_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

- `ECW_EC_gsec_2735` (рядок 225), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k1_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

- `ECW_EC_gsec_2754` (рядок 226), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k1_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

- `ECW_EC_gsec_333` (рядок 227), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k1_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

- `ECW_EC_tons_1078_type1` (рядок 228), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `Present_c`, `Kp_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078") || (Category in ("6567", "6568") && S.code in ("1078"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669 (немає в `Present_c`); 6669_1078 (немає в `Present_c`); 6670 (немає в `Present_c`); 6670_2754 (немає в `Present_c`); 6670_333 (немає в `Present_c`)

- `ECW_EC_tons_1078_type2` (рядок 229), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k2_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

- `ECW_EC_tons_2735_type1` (рядок 230), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `Present_c`, `Kp_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078") || (Category in ("6567", "6568") && S.code in ("1078"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669 (немає в `Present_c`); 6669_1078 (немає в `Present_c`); 6670 (немає в `Present_c`); 6670_2754 (немає в `Present_c`); 6670_333 (немає в `Present_c`)

- `ECW_EC_tons_2754_type2` (рядок 233), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k2_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

- `ECW_EC_tons_333_type2` (рядок 235), мапи: `Present`, `Q_ECW_C11_13_`, `n_ECW_C11_13_`, `k2_ECW_C11_13_`, `MF_ECW_C11_13_`
  - when: `(Category in ("0500(003)") && S.code in ("2735")) || Category in ("0500(003)_2735", "6567_1078", "6568_1078", "6669_1078", "6670_2754", "6670_333") || (Category in ("6567", "6568", "6669") && S.code in ("1078")) || (Category in ("6670") && S.code in ("2754", "333"))`
  - незастосовні: 0500(003)/333 (немає в `Present`); 0500(003)/1078 (немає в `Present`); 0500(003)/2754 (немає в `Present`); 6567/333 (немає в `Present`); 6567/2735 (немає в `Present`); 6567/2754 (немає в `Present`); 6568/333 (немає в `Present`); 6568/2735 (немає в `Present`); 6568/2754 (немає в `Present`); 6669/333 (немає в `Present`); 6669/2735 (немає в `Present`); 6669/2754 (немає в `Present`); 6670/1078 (немає в `Present`); 6670/2735 (немає в `Present`)

## ECW_C12_02.V3.ecrs

- `ECW_EC_gsec_301_type1` (рядок 540), мапи: `Present`, `k1_ECW_C12_02_`, `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c2`, `rNOx_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("301")) || Category in ("0009_301", "0025_301", "0035_301")`
  - незастосовні: 0009/304 (немає в `Present`); 0009/330 (немає в `Present`); 0009/337 (немає в `Present`); 0009/415 (немає в `Present`); 0009_304 (немає в `Present`); 0009_330 (немає в `Present`); 0009_337 (немає в `Present`); 0009_415 (немає в `Present`); 0025/304 (немає в `Present`); 0025/330 (немає в `Present`); 0025/337 (немає в `Present`); 0025/415 (немає в `Present`); 0025_304 (немає в `Present`); 0025_330 (немає в `Present`); 0025_337 (немає в `Present`); 0025_415 (немає в `Present`); 0035/304 (немає в `Present`); 0035/330 (немає в `Present`); 0035/337 (немає в `Present`); 0035/415 (немає в `Present`); 0035_304 (немає в `Present`); 0035_330 (немає в `Present`); 0035_337 (немає в `Present`); 0035_415 (немає в `Present`)

- `ECW_EC_gsec_301_type2` (рядок 541), мапи: `Present`, `k1_ECW_C12_02_`, `Present_c2`, `CNOx_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("301")) || Category in ("0009_301", "0025_301", "0035_301")`
  - незастосовні: 0009/304 (немає в `Present`); 0009/330 (немає в `Present`); 0009/337 (немає в `Present`); 0009/415 (немає в `Present`); 0009_304 (немає в `Present`); 0009_330 (немає в `Present`); 0009_337 (немає в `Present`); 0009_415 (немає в `Present`); 0025/304 (немає в `Present`); 0025/330 (немає в `Present`); 0025/337 (немає в `Present`); 0025/415 (немає в `Present`); 0025_304 (немає в `Present`); 0025_330 (немає в `Present`); 0025_337 (немає в `Present`); 0025_415 (немає в `Present`); 0035/304 (немає в `Present`); 0035/330 (немає в `Present`); 0035/337 (немає в `Present`); 0035/415 (немає в `Present`); 0035_304 (немає в `Present`); 0035_330 (немає в `Present`); 0035_337 (немає в `Present`); 0035_415 (немає в `Present`)

- `ECW_EC_gsec_304_type1` (рядок 542), мапи: `Present_c3`, `k5_ECW_C12_02_`, `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c2`, `rNOx_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("304")) || Category in ("0009_304", "0025_304", "0035_304")`
  - незастосовні: 0009/301 (немає в `Present_c3`); 0009/330 (немає в `Present_c3`); 0009/337 (немає в `Present_c3`); 0009/415 (немає в `Present_c3`); 0009_301 (немає в `Present_c3`); 0009_330 (немає в `Present_c3`); 0009_337 (немає в `Present_c3`); 0009_415 (немає в `Present_c3`); 0025/301 (немає в `Present_c3`); 0025/330 (немає в `Present_c3`); 0025/337 (немає в `Present_c3`); 0025/415 (немає в `Present_c3`); 0025_301 (немає в `Present_c3`); 0025_330 (немає в `Present_c3`); 0025_337 (немає в `Present_c3`); 0025_415 (немає в `Present_c3`); 0035/301 (немає в `Present_c3`); 0035/330 (немає в `Present_c3`); 0035/337 (немає в `Present_c3`); 0035/415 (немає в `Present_c3`); 0035_301 (немає в `Present_c3`); 0035_330 (немає в `Present_c3`); 0035_337 (немає в `Present_c3`); 0035_415 (немає в `Present_c3`)

- `ECW_EC_gsec_304_type2` (рядок 543), мапи: `Present_c3`, `k5_ECW_C12_02_`, `Present_c2`, `CNOx_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("304")) || Category in ("0009_304", "0025_304", "0035_304")`
  - незастосовні: 0009/301 (немає в `Present_c3`); 0009/330 (немає в `Present_c3`); 0009/337 (немає в `Present_c3`); 0009/415 (немає в `Present_c3`); 0009_301 (немає в `Present_c3`); 0009_330 (немає в `Present_c3`); 0009_337 (немає в `Present_c3`); 0009_415 (немає в `Present_c3`); 0025/301 (немає в `Present_c3`); 0025/330 (немає в `Present_c3`); 0025/337 (немає в `Present_c3`); 0025/415 (немає в `Present_c3`); 0025_301 (немає в `Present_c3`); 0025_330 (немає в `Present_c3`); 0025_337 (немає в `Present_c3`); 0025_415 (немає в `Present_c3`); 0035/301 (немає в `Present_c3`); 0035/330 (немає в `Present_c3`); 0035/337 (немає в `Present_c3`); 0035/415 (немає в `Present_c3`); 0035_301 (немає в `Present_c3`); 0035_330 (немає в `Present_c3`); 0035_337 (немає в `Present_c3`); 0035_415 (немає в `Present_c3`)

- `ECW_EC_gsec_330_type1` (рядок 544), мапи: `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c4`, `rSO2_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("330")) || Category in ("0009_330", "0025_330", "0035_330")`
  - незастосовні: 0009/301 (немає в `Present_c4`); 0009/304 (немає в `Present_c4`); 0009/337 (немає в `Present_c4`); 0009/415 (немає в `Present_c`); 0009_301 (немає в `Present_c4`); 0009_304 (немає в `Present_c4`); 0009_337 (немає в `Present_c4`); 0009_415 (немає в `Present_c`); 0025/301 (немає в `Present_c4`); 0025/304 (немає в `Present_c4`); 0025/337 (немає в `Present_c4`); 0025/415 (немає в `Present_c`); 0025_301 (немає в `Present_c4`); 0025_304 (немає в `Present_c4`); 0025_337 (немає в `Present_c4`); 0025_415 (немає в `Present_c`); 0035/301 (немає в `Present_c4`); 0035/304 (немає в `Present_c4`); 0035/337 (немає в `Present_c4`); 0035/415 (немає в `Present_c`); 0035_301 (немає в `Present_c4`); 0035_304 (немає в `Present_c4`); 0035_337 (немає в `Present_c4`); 0035_415 (немає в `Present_c`)

- `ECW_EC_gsec_330_type2` (рядок 545), мапи: `Present_c4`, `k6_ECW_C12_02_`, `k8_ECW_C12_02_`, `k7_ECW_C12_02_`, `n1_ECW_C12_02_`, `n2_ECW_C12_02_`, `nc_ECW_C12_02_`, `no_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("330")) || Category in ("0009_330", "0025_330", "0035_330")`
  - незастосовні: 0009/301 (немає в `Present_c4`); 0009/304 (немає в `Present_c4`); 0009/337 (немає в `Present_c4`); 0009/415 (немає в `Present_c4`); 0009_301 (немає в `Present_c4`); 0009_304 (немає в `Present_c4`); 0009_337 (немає в `Present_c4`); 0009_415 (немає в `Present_c4`); 0025/301 (немає в `Present_c4`); 0025/304 (немає в `Present_c4`); 0025/337 (немає в `Present_c4`); 0025/415 (немає в `Present_c4`); 0025_301 (немає в `Present_c4`); 0025_304 (немає в `Present_c4`); 0025_337 (немає в `Present_c4`); 0025_415 (немає в `Present_c4`); 0035/301 (немає в `Present_c4`); 0035/304 (немає в `Present_c4`); 0035/337 (немає в `Present_c4`); 0035/415 (немає в `Present_c4`); 0035_301 (немає в `Present_c4`); 0035_304 (немає в `Present_c4`); 0035_337 (немає в `Present_c4`); 0035_415 (немає в `Present_c4`)

- `ECW_EC_gsec_337_type1` (рядок 546), мапи: `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c5`, `rCO_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("337")) || Category in ("0009_337", "0025_337", "0035_337")`
  - незастосовні: 0009/301 (немає в `Present_c5`); 0009/304 (немає в `Present_c5`); 0009/330 (немає в `Present_c5`); 0009/415 (немає в `Present_c`); 0009_301 (немає в `Present_c5`); 0009_304 (немає в `Present_c5`); 0009_330 (немає в `Present_c5`); 0009_415 (немає в `Present_c`); 0025/301 (немає в `Present_c5`); 0025/304 (немає в `Present_c5`); 0025/330 (немає в `Present_c5`); 0025/415 (немає в `Present_c`); 0025_301 (немає в `Present_c5`); 0025_304 (немає в `Present_c5`); 0025_330 (немає в `Present_c5`); 0025_415 (немає в `Present_c`); 0035/301 (немає в `Present_c5`); 0035/304 (немає в `Present_c5`); 0035/330 (немає в `Present_c5`); 0035/415 (немає в `Present_c`); 0035_301 (немає в `Present_c5`); 0035_304 (немає в `Present_c5`); 0035_330 (немає в `Present_c5`); 0035_415 (немає в `Present_c`)

- `ECW_EC_gsec_337_type2` (рядок 547), мапи: `Present_c5`, `CCO_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("337")) || Category in ("0009_337", "0025_337", "0035_337")`
  - незастосовні: 0009/301 (немає в `Present_c5`); 0009/304 (немає в `Present_c5`); 0009/330 (немає в `Present_c5`); 0009/415 (немає в `Present_c5`); 0009_301 (немає в `Present_c5`); 0009_304 (немає в `Present_c5`); 0009_330 (немає в `Present_c5`); 0009_415 (немає в `Present_c5`); 0025/301 (немає в `Present_c5`); 0025/304 (немає в `Present_c5`); 0025/330 (немає в `Present_c5`); 0025/415 (немає в `Present_c5`); 0025_301 (немає в `Present_c5`); 0025_304 (немає в `Present_c5`); 0025_330 (немає в `Present_c5`); 0025_415 (немає в `Present_c5`); 0035/301 (немає в `Present_c5`); 0035/304 (немає в `Present_c5`); 0035/330 (немає в `Present_c5`); 0035/415 (немає в `Present_c5`); 0035_301 (немає в `Present_c5`); 0035_304 (немає в `Present_c5`); 0035_330 (немає в `Present_c5`); 0035_415 (немає в `Present_c5`)

- `ECW_EC_gsec_415_type2` (рядок 549), мапи: `Present_c6`, `C1C5_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("415")) || Category in ("0009_415", "0025_415", "0035_415")`
  - незастосовні: 0009/301 (немає в `Present_c6`); 0009/304 (немає в `Present_c6`); 0009/330 (немає в `Present_c6`); 0009/337 (немає в `Present_c6`); 0009_301 (немає в `Present_c6`); 0009_304 (немає в `Present_c6`); 0009_330 (немає в `Present_c6`); 0009_337 (немає в `Present_c6`); 0025/301 (немає в `Present_c6`); 0025/304 (немає в `Present_c6`); 0025/330 (немає в `Present_c6`); 0025/337 (немає в `Present_c6`); 0025_301 (немає в `Present_c6`); 0025_304 (немає в `Present_c6`); 0025_330 (немає в `Present_c6`); 0025_337 (немає в `Present_c6`); 0035/301 (немає в `Present_c6`); 0035/304 (немає в `Present_c6`); 0035/330 (немає в `Present_c6`); 0035/337 (немає в `Present_c6`); 0035_301 (немає в `Present_c6`); 0035_304 (немає в `Present_c6`); 0035_330 (немає в `Present_c6`); 0035_337 (немає в `Present_c6`)

- `ECW_EC_tons_301_type1` (рядок 550), мапи: `Present`, `k1_ECW_C12_02_`, `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c2`, `rNOx_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("301")) || Category in ("0009_301", "0025_301", "0035_301")`
  - незастосовні: 0009/304 (немає в `Present`); 0009/330 (немає в `Present`); 0009/337 (немає в `Present`); 0009/415 (немає в `Present`); 0009_304 (немає в `Present`); 0009_330 (немає в `Present`); 0009_337 (немає в `Present`); 0009_415 (немає в `Present`); 0025/304 (немає в `Present`); 0025/330 (немає в `Present`); 0025/337 (немає в `Present`); 0025/415 (немає в `Present`); 0025_304 (немає в `Present`); 0025_330 (немає в `Present`); 0025_337 (немає в `Present`); 0025_415 (немає в `Present`); 0035/304 (немає в `Present`); 0035/330 (немає в `Present`); 0035/337 (немає в `Present`); 0035/415 (немає в `Present`); 0035_304 (немає в `Present`); 0035_330 (немає в `Present`); 0035_337 (немає в `Present`); 0035_415 (немає в `Present`)

- `ECW_EC_tons_301_type2` (рядок 551), мапи: `Present`, `k1_ECW_C12_02_`, `Present_c2`, `CNOx_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("301")) || Category in ("0009_301", "0025_301", "0035_301")`
  - незастосовні: 0009/304 (немає в `Present`); 0009/330 (немає в `Present`); 0009/337 (немає в `Present`); 0009/415 (немає в `Present`); 0009_304 (немає в `Present`); 0009_330 (немає в `Present`); 0009_337 (немає в `Present`); 0009_415 (немає в `Present`); 0025/304 (немає в `Present`); 0025/330 (немає в `Present`); 0025/337 (немає в `Present`); 0025/415 (немає в `Present`); 0025_304 (немає в `Present`); 0025_330 (немає в `Present`); 0025_337 (немає в `Present`); 0025_415 (немає в `Present`); 0035/304 (немає в `Present`); 0035/330 (немає в `Present`); 0035/337 (немає в `Present`); 0035/415 (немає в `Present`); 0035_304 (немає в `Present`); 0035_330 (немає в `Present`); 0035_337 (немає в `Present`); 0035_415 (немає в `Present`)

- `ECW_EC_tons_304_type1` (рядок 552), мапи: `Present_c3`, `k5_ECW_C12_02_`, `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c2`, `rNOx_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("304")) || Category in ("0009_304", "0025_304", "0035_304")`
  - незастосовні: 0009/301 (немає в `Present_c3`); 0009/330 (немає в `Present_c3`); 0009/337 (немає в `Present_c3`); 0009/415 (немає в `Present_c3`); 0009_301 (немає в `Present_c3`); 0009_330 (немає в `Present_c3`); 0009_337 (немає в `Present_c3`); 0009_415 (немає в `Present_c3`); 0025/301 (немає в `Present_c3`); 0025/330 (немає в `Present_c3`); 0025/337 (немає в `Present_c3`); 0025/415 (немає в `Present_c3`); 0025_301 (немає в `Present_c3`); 0025_330 (немає в `Present_c3`); 0025_337 (немає в `Present_c3`); 0025_415 (немає в `Present_c3`); 0035/301 (немає в `Present_c3`); 0035/330 (немає в `Present_c3`); 0035/337 (немає в `Present_c3`); 0035/415 (немає в `Present_c3`); 0035_301 (немає в `Present_c3`); 0035_330 (немає в `Present_c3`); 0035_337 (немає в `Present_c3`); 0035_415 (немає в `Present_c3`)

- `ECW_EC_tons_304_type2` (рядок 553), мапи: `Present_c3`, `k5_ECW_C12_02_`, `Present_c2`, `CNOx_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("304")) || Category in ("0009_304", "0025_304", "0035_304")`
  - незастосовні: 0009/301 (немає в `Present_c3`); 0009/330 (немає в `Present_c3`); 0009/337 (немає в `Present_c3`); 0009/415 (немає в `Present_c3`); 0009_301 (немає в `Present_c3`); 0009_330 (немає в `Present_c3`); 0009_337 (немає в `Present_c3`); 0009_415 (немає в `Present_c3`); 0025/301 (немає в `Present_c3`); 0025/330 (немає в `Present_c3`); 0025/337 (немає в `Present_c3`); 0025/415 (немає в `Present_c3`); 0025_301 (немає в `Present_c3`); 0025_330 (немає в `Present_c3`); 0025_337 (немає в `Present_c3`); 0025_415 (немає в `Present_c3`); 0035/301 (немає в `Present_c3`); 0035/330 (немає в `Present_c3`); 0035/337 (немає в `Present_c3`); 0035/415 (немає в `Present_c3`); 0035_301 (немає в `Present_c3`); 0035_330 (немає в `Present_c3`); 0035_337 (немає в `Present_c3`); 0035_415 (немає в `Present_c3`)

- `ECW_EC_tons_330_type1` (рядок 554), мапи: `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c4`, `rSO2_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("330")) || Category in ("0009_330", "0025_330", "0035_330")`
  - незастосовні: 0009/301 (немає в `Present_c4`); 0009/304 (немає в `Present_c4`); 0009/337 (немає в `Present_c4`); 0009/415 (немає в `Present_c`); 0009_301 (немає в `Present_c4`); 0009_304 (немає в `Present_c4`); 0009_337 (немає в `Present_c4`); 0009_415 (немає в `Present_c`); 0025/301 (немає в `Present_c4`); 0025/304 (немає в `Present_c4`); 0025/337 (немає в `Present_c4`); 0025/415 (немає в `Present_c`); 0025_301 (немає в `Present_c4`); 0025_304 (немає в `Present_c4`); 0025_337 (немає в `Present_c4`); 0025_415 (немає в `Present_c`); 0035/301 (немає в `Present_c4`); 0035/304 (немає в `Present_c4`); 0035/337 (немає в `Present_c4`); 0035/415 (немає в `Present_c`); 0035_301 (немає в `Present_c4`); 0035_304 (немає в `Present_c4`); 0035_337 (немає в `Present_c4`); 0035_415 (немає в `Present_c`)

- `ECW_EC_tons_330_type2` (рядок 555), мапи: `Present_c4`, `k6_ECW_C12_02_`, `k7_ECW_C12_02_`, `n1_ECW_C12_02_`, `n2_ECW_C12_02_`, `nc_ECW_C12_02_`, `no_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("330")) || Category in ("0009_330", "0025_330", "0035_330")`
  - незастосовні: 0009/301 (немає в `Present_c4`); 0009/304 (немає в `Present_c4`); 0009/337 (немає в `Present_c4`); 0009/415 (немає в `Present_c4`); 0009_301 (немає в `Present_c4`); 0009_304 (немає в `Present_c4`); 0009_337 (немає в `Present_c4`); 0009_415 (немає в `Present_c4`); 0025/301 (немає в `Present_c4`); 0025/304 (немає в `Present_c4`); 0025/337 (немає в `Present_c4`); 0025/415 (немає в `Present_c4`); 0025_301 (немає в `Present_c4`); 0025_304 (немає в `Present_c4`); 0025_337 (немає в `Present_c4`); 0025_415 (немає в `Present_c4`); 0035/301 (немає в `Present_c4`); 0035/304 (немає в `Present_c4`); 0035/337 (немає в `Present_c4`); 0035/415 (немає в `Present_c4`); 0035_301 (немає в `Present_c4`); 0035_304 (немає в `Present_c4`); 0035_337 (немає в `Present_c4`); 0035_415 (немає в `Present_c4`)

- `ECW_EC_tons_337_type1` (рядок 556), мапи: `Present_c`, `k2_ECW_C12_02_`, `k3_ECW_C12_02_`, `Present_c5`, `rCO_ECW_C12_02_`, `a_ECW_C12_02_`, `a0_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("337")) || Category in ("0009_337", "0025_337", "0035_337")`
  - незастосовні: 0009/301 (немає в `Present_c5`); 0009/304 (немає в `Present_c5`); 0009/330 (немає в `Present_c5`); 0009/415 (немає в `Present_c`); 0009_301 (немає в `Present_c5`); 0009_304 (немає в `Present_c5`); 0009_330 (немає в `Present_c5`); 0009_415 (немає в `Present_c`); 0025/301 (немає в `Present_c5`); 0025/304 (немає в `Present_c5`); 0025/330 (немає в `Present_c5`); 0025/415 (немає в `Present_c`); 0025_301 (немає в `Present_c5`); 0025_304 (немає в `Present_c5`); 0025_330 (немає в `Present_c5`); 0025_415 (немає в `Present_c`); 0035/301 (немає в `Present_c5`); 0035/304 (немає в `Present_c5`); 0035/330 (немає в `Present_c5`); 0035/415 (немає в `Present_c`); 0035_301 (немає в `Present_c5`); 0035_304 (немає в `Present_c5`); 0035_330 (немає в `Present_c5`); 0035_415 (немає в `Present_c`)

- `ECW_EC_tons_337_type2` (рядок 557), мапи: `Present_c5`, `CCO_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("337")) || Category in ("0009_337", "0025_337", "0035_337")`
  - незастосовні: 0009/301 (немає в `Present_c5`); 0009/304 (немає в `Present_c5`); 0009/330 (немає в `Present_c5`); 0009/415 (немає в `Present_c5`); 0009_301 (немає в `Present_c5`); 0009_304 (немає в `Present_c5`); 0009_330 (немає в `Present_c5`); 0009_415 (немає в `Present_c5`); 0025/301 (немає в `Present_c5`); 0025/304 (немає в `Present_c5`); 0025/330 (немає в `Present_c5`); 0025/415 (немає в `Present_c5`); 0025_301 (немає в `Present_c5`); 0025_304 (немає в `Present_c5`); 0025_330 (немає в `Present_c5`); 0025_415 (немає в `Present_c5`); 0035/301 (немає в `Present_c5`); 0035/304 (немає в `Present_c5`); 0035/330 (немає в `Present_c5`); 0035/415 (немає в `Present_c5`); 0035_301 (немає в `Present_c5`); 0035_304 (немає в `Present_c5`); 0035_330 (немає в `Present_c5`); 0035_415 (немає в `Present_c5`)

- `ECW_EC_tons_415_type2` (рядок 559), мапи: `Present_c6`, `C1C5_ECW_C12_02_`
  - when: `(Category in ("0009", "0025", "0035") && S.code in ("415")) || Category in ("0009_415", "0025_415", "0035_415")`
  - незастосовні: 0009/301 (немає в `Present_c6`); 0009/304 (немає в `Present_c6`); 0009/330 (немає в `Present_c6`); 0009/337 (немає в `Present_c6`); 0009_301 (немає в `Present_c6`); 0009_304 (немає в `Present_c6`); 0009_330 (немає в `Present_c6`); 0009_337 (немає в `Present_c6`); 0025/301 (немає в `Present_c6`); 0025/304 (немає в `Present_c6`); 0025/330 (немає в `Present_c6`); 0025/337 (немає в `Present_c6`); 0025_301 (немає в `Present_c6`); 0025_304 (немає в `Present_c6`); 0025_330 (немає в `Present_c6`); 0025_337 (немає в `Present_c6`); 0035/301 (немає в `Present_c6`); 0035/304 (немає в `Present_c6`); 0035/330 (немає в `Present_c6`); 0035/337 (немає в `Present_c6`); 0035_301 (немає в `Present_c6`); 0035_304 (немає в `Present_c6`); 0035_330 (немає в `Present_c6`); 0035_337 (немає в `Present_c6`)
