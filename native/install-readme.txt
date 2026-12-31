Heroes Post for HotA
====================

Heroes Post adds a button to HotA's multiplayer screen: online games through a server,
which you can leave and return to during simultaneous turns.

It works with HotA 1.8.1 and the HD Mod that comes with it. With any other version the
button does not appear.

The easy way: run HeroesPost-Setup.exe. It finds HotA, checks the version and installs.

By hand:
1. Close HotA.
2. Copy version.dll and HeroesPost.Native.dll into the HotA folder (the one with
   h3hota HD.exe). If that folder already has a version.dll, it belongs to another mod:
   Heroes Post cannot be installed beside it.
3. Start HotA, open its multiplayer screen and press Heroes Post, below the connection
   types. The first time, it asks for the address of your server (whoever runs it can tell
   you); then sign in or register. The Server button in the lobby changes the address.

Wait for the server's End Turn save confirmation before closing HotA. A server
with the merger can advance the day when everyone has ended their turn, even
when all players are offline. When simultaneous turns end, stay online and use
HotA's own multiplayer saves. Use an HTTPS server for encrypted game traffic.
Upgrade the server before installing the new client.

Only you decide how to defend your seat. If a battle or choice needs you, the
game waits. Check your games in the lobby and press Continue to take control.

The manual ZIP includes an optional PowerShell helper. Save a private recovery
code before you need it. Replace the server address and name in this example.
  .\HeroesPost-Account.ps1 -Server https://example.org -Name Alice -Action RecoveryCode
Other actions are ChangePassword, Recover, Games and Archive (requires -GameId).
The script prompts for passwords. A new code replaces the previous one.

To remove it, delete version.dll and every file starting with HeroesPost. from the HotA folder.

Project: https://github.com/CantCastThatYet/homm3-play-by-email


Heroes Post для HotA
====================

Heroes Post добавляет кнопку на экран сетевой игры HotA: онлайн-игры через сервер,
из которых можно выйти и вернуться во время одновременных ходов.

Работает с HotA 1.8.1 и входящим в неё HD Mod. С другими версиями кнопка не появится.

Проще всего: запустите HeroesPost-Setup.exe. Он сам найдёт HotA, проверит версию и
установит мод.

Вручную:
1. Закройте HotA.
2. Скопируйте version.dll и HeroesPost.Native.dll в папку HotA (где лежит h3hota HD.exe).
   Если там уже есть version.dll, он от другого мода: рядом с ним Heroes Post установить
   нельзя.
3. Запустите HotA, откройте экран сетевой игры и нажмите Heroes Post под типами подключения.
   В первый раз он спросит адрес вашего сервера (его скажет тот, кто держит сервер); затем
   войдите или зарегистрируйтесь. Кнопка Server в лобби меняет адрес.

Перед выходом дождитесь подтверждения сохранения хода на сервере. Если все
игроки закончили ход, сервер с настроенным модулем смены дня может начать
следующий день, даже если все вышли. Когда одновременные ходы заканчиваются,
оставайтесь в игре и используйте сетевые сохранения HotA. Для шифрования
используйте сервер HTTPS. Сначала обновите сервер, затем мод.

Только вы решаете, как защищаться в бою. Если требуется ваше решение, игра
ждёт вас. Откройте список своих игр в лобби и нажмите Continue.

В ZIP есть скрипт PowerShell для управления учётной записью. Заранее сохраните
код восстановления в надёжном месте. Укажите свой сервер и имя игрока.
  .\HeroesPost-Account.ps1 -Server https://example.org -Name Alice -Action RecoveryCode
Другие команды — ChangePassword, Recover, Games и Archive (нужен -GameId).

Чтобы удалить мод, удалите из папки HotA файл version.dll и все файлы, имена которых
начинаются с HeroesPost.
