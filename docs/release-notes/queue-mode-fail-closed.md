# Примітки до оновлення: режим черги задач обов'язковий (fx-recalc-queue-mode-fail-closed, P1)

Міграцій і нових прав служби (`GRANT`) немає.

## `Jobs:Queue:Mode` поза Development — обов'язковий ⚠ Action required (лише для ручних інсталяцій)

**Було.** `appsettings.json` задавав `Jobs:Queue:Mode = Quartz`. Недійсне значення (`Databse`, `1`) `EcrApi` і раніше
відхиляв на старті; мовчки на `Quartz` переходила лише інсталяція, що **втратила ключ** — тоді черга йшла в процесі `EcrApi`: продовження перерахунку на місці, злиття
каскадів і пропуск незмінних документів працюють лише з `Database`. У Production це було лише попередження.

**Стало.**
- У `appsettings.json` типового значення немає. Поза середовищем Development `EcrApi` без ключа не стартує й пише рядок
  `Jobs:Queue:Mode = «»: required outside Development …` (змінна `ECR_Jobs__Queue__Mode`).
- Недійсне значення, як і раніше, зупиняє старт рядком у журналі ECR; тепер і сам читач режиму (перевірка `worker`,
  монітор бюджету, процес воркера) не підміняє його на `Quartz`/`InProcess` — і для `Jobs:Queue:Mode`, і для
  `Jobs:Recalculation:Executor`.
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
- Комплекти вікон поза git (`C:\ecr-wt\<bNN>-live-window`, функції `Set-LiveEnv`/`Start-OwnApi`) і старі копії
  `tools/live` (`C:\ecr-wt\deploy-main`): перед наступною репетицією копія має задавати `ECR_Jobs__Queue__Mode=Quartz`,
  live — `Database`.

Live-стенд: `Start-LiveApp.ps1 -QueueMode Database` уже задає `ECR_Jobs__Queue__Mode=Database` явно (так працює з 10.12);
копія (`-QueueMode InProcess`) тепер задає `Quartz` явно.
