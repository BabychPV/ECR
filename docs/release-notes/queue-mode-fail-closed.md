# Примітки до оновлення: режим черги задач обов'язковий (fx-recalc-queue-mode-fail-closed, P1)

Міграцій і нових прав служби (`GRANT`) немає.

## `Jobs:Queue:Mode` поза Development — обов'язковий ⚠ Action required (лише для ручних інсталяцій)

**Було.** `appsettings.json` задавав `Jobs:Queue:Mode = Quartz`, а недійсне значення (`Databse`, `1`) читалось як `Quartz`.
Інсталяція, що втратила ключ, тихо переходила на чергу в процесі `EcrApi`: продовження перерахунку на місці, злиття
каскадів і пропуск незмінних документів працюють лише з `Database`. У Production це було лише попередження.

**Стало.**
- У `appsettings.json` типового значення немає. Поза середовищем Development `EcrApi` без ключа не стартує й пише рядок
  `Jobs:Queue:Mode = «»: обов'язковий поза Development …` (змінна `ECR_Jobs__Queue__Mode`).
- Недійсне значення зупиняє старт у будь-якому середовищі — і `Jobs:Queue:Mode`, і `Jobs:Recalculation:Executor`
  (числа теж: `1` більше не означає `Database`).
- `Jobs:NightlyCatchUp:Enabled` перевіряється як булеве (`flase` зупиняє старт, а не лишає наздоганяння ввімкненим).
- Явний `Quartz` у Production дозволений (мала інсталяція без `EcrWorker`) — з попередженням, як і раніше.

**Що зробити перед оновленням.**
- Оновлення через `tools/deploy-ecr.ps1` (штатний шлях): нічого. Скрипт на кожному запуску пише в
  `Services\EcrApi\Environment` `ECR_Jobs__Queue__Mode=Database` (служба `EcrWorker` є) або `Quartz` (служби немає),
  а якщо режим задано у `%ProgramData%\ECR\config\appsettings.Production.json` — лишає значення файлу.
- Ручний `msiexec` без `deploy-ecr.ps1`: MSI стирає `Environment` служби, тож разом із рядком підключення задайте
  `ECR_Jobs__Queue__Mode=Database` (зі службою `EcrWorker`) або `Quartz`. Перевірка до старту:
  `(Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\EcrApi).Environment | Select-String Jobs__Queue__Mode`.
- Власні скрипти запуску поза службою (`dotnet Ecr.Api.dll` без launch-профілю = Production): задайте
  `ECR_Jobs__Queue__Mode` явно. Скрипти репозиторію (`smoke.ps1`, `e2e-stand.ps1`, `setup-dev-db.ps1`,
  `tools/live/Start-LiveApp.ps1`, `tools/heavy/Invoke-HeavyNightly.ps1`, `tools/hse401/Start-Hse401Stand.ps1`) уже
  задають його самі; для копій live брати `Start-LiveApp.ps1` з тієї самої версії.

Live-стенд: `Start-LiveApp.ps1 -QueueMode Database` уже задає `ECR_Jobs__Queue__Mode=Database` явно (так працює з 10.12);
копія (`-QueueMode InProcess`) тепер задає `Quartz` явно.
