# Silksong Co-op — форк coopfix

**Форк кооперативного мода для Hollow Knight: Silksong**, оригинал которого создал
**[Nirok85](https://github.com/Nirok85)** и участники проекта
([Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod), лицензия MIT).

Форк сохраняет кооперативное ядро оригинального мода и добавляет собственные исправления и
возможности. Собственная работа началась **16.12.2026** с исходников upstream-версии
**4.0.4-beta** (сетевой протокол **v15**): первая сборка форка — `4.0.4-beta-coopfix`,
текущий публичный релиз — **4.1.17 (coopfix35)**; первым публичным релизом был 4.1.13 (coopfix31). Всё, что изменено относительно 4.0.4-beta, описано в
[FORK-CHANGELOG.md](FORK-CHANGELOG.md); история upstream до форка — в
[CHANGELOG.md](CHANGELOG.md).

[English version](README.md)

## Авторство и база форка

| | |
| --- | --- |
| Оригинальный мод | [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod) — автор **Nirok85** и участники, MIT |
| База форка | исходники upstream **4.0.4-beta**, протокол **v15** |
| Собственная работа с | **16.12.2026** — `4.0.4-beta-coopfix` → `4.1.31-beta` / `coopfix49` (20.12.2026, бета-пререлиз) |
| Лицензия | MIT — копирайт оригинала сохранён, добавлены строки о модификациях форка (см. [LICENSE](LICENSE)) |
| Аддитивные пакеты протокола | `0x57` BossFsmEvent, `0x58` EnemyDropSync, `0x59` BossFsmStateReport, `0x5A` BattleSceneSync, `0x5B` CollectableStackSync, `0x5C` QuestProgress, `0x5D` MapProgress, `0x5E` BossProgress, `0x60` WorldUnlockSync, `0x61` ChatMessage, `0x62` BossCoop, `0x63` RebindCocoon, `0x64` SessionFlow, `0x65` PlayerLook, `0x66` WalletCocoon, `0x67` CutsceneRide, `0x68` HostRules, `0x69` HostScene (0x5F CoopSignal удалён; протокол остаётся v15) |

## Что форк добавляет к upstream 4.0.4-beta

- **Стабильность и совместимость с игрой**: привязка хуков под игру 1.1.33404, готовность
  сохранения в комнатах с катсценами, возрождение через штатный `HeroController.Respawn()`,
  исправления спавна/поворота клона и скина, авто-ресинк при десинке, исправления скина и меню F10.
- **Синхронизация мира и косметики**: персистентные состояния (гео-скалы, ломаемые объекты),
  лианы, заражённые нарывы, срезаемые платформы, рычаги и нажимные плиты, трава, подобранные
  предметы, догоняющая рассылка при входе напарника в комнату и позднем подключении.
- **Боссы**: ретрансляция FSM-событий и выравнивание фаз, двусторонний выбор фазы (0x59),
  счётчики арен BattleScene (0x5A), флаги победы над боссами и «шёлковые сердца» для поздно
  зашедших (0x5E).
- **Враги и дроп**: коррекция позиций, выравнивание FSM-состояний обычных мобов, синхронизация
  выпавших дропов (0x58), исправления подбора (стабильные ключи дропа, отложенные клеймы,
  при одновременном убийстве побеждает ролл хоста).
- **Открытия мира (0x60)**: флаги станций/труб быстрого перемещения, пины и метки карты,
  встреченные скамейки/коконы и открытые локации подлодки; **скип сюжетки с прислужницей
  капеллы** в Bone Bottom; **исправление закрытых ворот арены первого мини-босса** (Moss Mother,
  `Tut_03`).
- **Прогресс для поздно зашедших**: прогресс квестов (0x5C), открытие карты (0x5D), флаги
  открытых карт, полный снимок квестов и ключевые предметы в первичном снимке, стеки расходников (0x5B).
- **Карта**: иконки напарников на карте комнаты и на обзорной карте зон, цвет по слоту игрока.
- **3 игрока**: слоты игроков и цвет P3, `SteamMaxPlayers = 3` по умолчанию, возрождение,
  спектатор и HUD для 3 игроков.
- **UI / удобство**: фиолетовое меню F10 с отдельной вкладкой SYNC, тосты снизу справа с
  исправленными скруглениями, состояние напарника в водяном знаке, подпись «След рывка
  напарников», **кнопка резервной копии сохранения** в меню,
  **автосохранение диагностики** при завершении сессии.
- **Чат в игре (клавиша T)** и команды хоста `/set bosshp|bosshpfixed|bosswait|rebind*`.
- **Кооп-фичи 4.1.14**: боссы ждут всех в арене и получают 150/200/250% HP (15 боссов Act 1),
  волновые арены вместе; падение в бою → наблюдение → возврат с полным здоровьем и розариями;
  **Rebind-кокон** (лежачего поднимает Bind напарника, кольцо дистанции, Jump — отпустить);
  кошелёк в общий кокон; магазины/награды один раз для всех; **Waiting Room** с синхронным
  стартом; автосохранение хоста; цвет платья и ники над головой; общие катсцены Act 1 и
  личные поездки.

Полный список по версиям — в [FORK-CHANGELOG.md](FORK-CHANGELOG.md).

## Статус

- Версия **4.1.31 / coopfix49**, протокол **v15**, версия игры для привязок: **1.1.33404**.
- Локальные проверки этого дерева: сборка Release 0 предупреждений / 0 ошибок, xUnit
  **2727/2727**, BindingCheck **64 метода / 7 полей**, exe-проверки 55 / 8/8 / 36/36 / 50.
- 4.1.31-beta — синхронизированы все рычагоподобные активаторы через прежний пакет
  `LeverActivated` (unlockable `Open`/`Opened`, `ActivatingBase`, люк, TempGate, постоянный
  активатор, простая кнопка, временные/ловушечные плиты, бинарный переключатель, кольцо
  гарпуна, ворот, колокольная группа/замок, мост-ловушка, цилиндр шестерён, диал-дверь,
  рычаг статуи босса, удар по копилке); полная синхронизация предметов — Relics,
  MateriumCollected (Craftmetal «Tool Metal»), счётчики журнала, депозиты сувениров и
  реелбагов и привязанные к предметам int-поля идут namespaced-записями `CollectableStackSync`
  и в снимке для поздно зашедших; `KeyItemBools` расширен недостающими unique-bool
  коллектаблов (`CollectedToolMetal`, …), магазинными флагами, приманками и 27 блохами;
  `PersistentIntItem` применяется без загруженного значения. Включает 4.1.30 (скин панели HP
  напарника и HP/шёлк после возрождения, дубли коконов, одноразовый подбор куска маски/шпули,
  переигрываемые импульсы рычагов), 4.1.29 (HP/фаза босса от хоста, лаг клона при хитстопе),
  4.1.28 (свежий Down после Freed, неуязвимость возрождения, ShowHero, перепоказ кокона),
  4.1.27 (откат маркеров/цветов/`0x6A` из 4.1.26) и 4.1.25-beta. Живая игра на дереве 4.1.31
  ещё впереди — последний публичный релиз пока 4.1.17.
- Бета-пререлиз: [v4.1.31-beta (coopfix49)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.31-beta);
  прошлая бета: [v4.1.30-beta (coopfix48)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.30-beta);
  прошлая бета: [v4.1.29-beta (coopfix47)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.29-beta);
  прошлая бета: [v4.1.28-beta (coopfix46)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.28-beta);
  прошлая бета: [v4.1.27-beta (coopfix45)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.27-beta);
  прошлая бета: [v4.1.26-beta (coopfix44)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.26-beta);
  прошлая бета: [v4.1.25-beta (coopfix43)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.25-beta);
  прошлая бета: [v4.1.24-beta (coopfix42)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.24-beta);
  прошлая бета: [v4.1.23-beta (coopfix41)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.23-beta);
  прошлая бета: [v4.1.22-beta (coopfix40)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.22-beta);
  прошлая бета: [v4.1.21-beta (coopfix39)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.21-beta);
  прошлая бета: [v4.1.20-beta (coopfix38)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.20-beta);
  прошлая бета: [v4.1.19-beta (coopfix37)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.19-beta);
  прошлая бета: [v4.1.18-beta (coopfix36)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.18-beta);
  Опубликовано: [v4.1.17 (coopfix35)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.17);
  первым публичным релизом был [v4.1.13 (coopfix31)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.13).

## Бета-релизы

Готовые бета-сборки прикреплены к GitHub prerelease:
[Releases](https://github.com/Mistic3131/Co-op-Silksong-/releases). В каждом релизе:

- `SilksongCoop_<версия>-coopfix<N>_plugin-only.zip` — два DLL для уже установленного
  BepInEx 5.4.21;
- `SilksongCoop_<версия>-coopfix<N>_full.zip` — полный пакет с BepInEx 5.4.21 и `winhttp.dll`.

Первый полный релиз (не prerelease): [4.1.13 (coopfix31)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.13).
Бета-сборки остаются prerelease, например
[4.1.12-beta (coopfix30)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.12-beta).
Ставьте одинаковый релиз на оба клиента.

## Горячие клавиши

- **F10** — открыть/закрыть кооп-меню
- **F9** — слежение камеры за напарником (режим наблюдателя)
- **F11** — панель сетевой диагностики

Клавиши и игровые опции — в `BepInEx/config/com.silksong.coop.cfg`.

## Установка

Файлы мода: `SilksongCoop.Core.dll` и `SilksongCoop.Mod.dll`.

1. Закройте игру. У обоих игроков должна быть **одна и та же сборка**.
2. Скопируйте оба DLL в `...\Hollow Knight Silksong\BepInEx\plugins\SilksongCoop\`
   (BepInEx 5.4.21; полный пакет также содержит BepInEx и `winhttp.dll`).
3. Запустите игру через Steam, загрузите сохранение и нажмите **F10**.

Сетевые требования, защита сохранений и модель доверия описаны в документации upstream:
[docs/](docs/README.md), [SECURITY.md](SECURITY.md), [assets/INSTALL.txt](assets/INSTALL.txt).

## Обмен прогрессом

В v15 валюта, инвентарь и квестовые флаги из белого списка по умолчанию **выключены**.
Откройте **F10 → SYNC**, подтвердите, что сделали резервную копию сохранения, и выберите
одинаковые галочки обмена у обоих игроков (при расхождении соединение отклоняется). Галочка о
бэкапе фиксирует только подтверждение; кнопка форка **«Создать резервную копию сохранения»**
копирует папку активного слота в `BepInEx/SilksongCoop-save-backups/save-<profileID>-<yyyyMMdd-HHmmss>/`
и хранит 5 последних копий.

## Сборка и тесты из исходников

```powershell
dotnet build SilksongCoop.sln -c Release `
  -p:ManagedDir="<игра>\Hollow Knight Silksong_Data\Managed"
dotnet test tests\SilksongCoop.Tests\bin\Release\net8.0\SilksongCoop.Tests.dll
```

Дополнительные проверки: `tools\SilksongCoop.BindingCheck` и exe-проверки в
`tests\SilksongCoop.{ModSourceChecks,SolSessionChecks,WalletPumpChecks,RuntimeChecks}`.
Процесс сборки и релиза upstream — в [docs/RELEASING.md](docs/RELEASING.md) и
[docs/testing.md](docs/testing.md).

## Авторы и лицензия

- Оригинальный мод: **Nirok85** и участники — [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod)
- Изменения форка с 4.0.4-beta: **Mistic3131**
- Лицензия: [MIT](LICENSE) (копирайт оригинала (c) 2026 Nirok85 и участники сохранён).
- Сторонние компоненты перечислены в [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Неофициальный фанатский мод, не связан с Team Cherry.
