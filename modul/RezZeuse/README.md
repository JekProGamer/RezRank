# RezZeuse

Отдельный CounterStrikeSharp-модуль для RezRank. Целевой runtime — .NET 10.

## Поведение

- При спавне модуль читает XP игрока из таблицы `rezrank_players`.
- Если XP не ниже `RequiredMinXp`, выдаёт Zeus или восстанавливает его заряд.
- После выстрела Zeus остаётся в инвентаре, но заряд равен нулю.
- Если у игрока есть SSG 08 (`weapon_ssg08`), модуль переключает его на слот 1. SSG 08 модуль не выдаёт.
- Через `RechargeSeconds` заряд Zeus восстанавливается до 1.
- Повторные Zeus не создаются, если оружие уже есть.

## Сборка

Из каталога `modul/RezZeuse`:

```bash
dotnet restore
dotnet build -c Release
```

Скопировать содержимое `bin/Release/RezZeuse/` в:

```
game/csgo/addons/counterstrikesharp/plugins/RezZeuse/
```

## Настройка

В `config.json` указать те же параметры MySQL, что используются RezRank. По умолчанию порог — Gold Nova I / 1400 XP. Если в основном `config.json` RezRank изменён порог Gold Nova I, синхронизировать `RequiredMinXp` вручную.

Перед первым запуском заменить `CHANGE_ME` на пароль MySQL.

> Важно: это первая реализация модуля. Её нужно проверить на тестовом сервере: конкретная версия CS2 может по-разному обрабатывать повторное восстановление Clip1 у Zeus после выстрела.
