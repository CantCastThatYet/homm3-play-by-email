# Changelog

What changed for players and server hosts in each release of the Heroes Post patch and server.
The release workflow publishes each version's section with its GitHub release.

## [0.1.7] - 2026-12-31

### Added
- A server with a private, patched HotA installation can advance simultaneous turns
  after everyone finishes, even when everyone has left. Players who leave mid-turn
  keep their seats. The server never ends an unfinished turn for them.
- The game waits for an absent defender. The lobby shows who must return.
  Press **Continue** to defend your seat. Only the player can make that decision.
- Windows and x86-64 Linux merger support, optional prestarted workers and a limit
  on concurrent games. The optional Wine image contains no game data.
- HTTPS connections use encrypted WebSockets for the in-game lobby and game relay.
  Update the server first. HTTP connections still use plaintext TCP.
- The manual ZIP includes a PowerShell helper for changing a password, generating
  a recovery code, recovering an account, listing games and archiving inactive games.
  Generate a code before you need it. The host can archive a started game once
  everyone leaves. Automatic inactivity archiving is off by default.

### Fixed
- When the first player ends last, Continue can restore the next day's controls
  even if all three players left before the change of day.
- Continue identifies both the game and the seat, even when names are identical.
- Middle players in a three-player game can forward the turn while away. Only
  the last colour runs the AI. Players see a day change instead of a false return
  and departure when a worker takes their seat.
- Binary save differences larger than 16 KiB now upload successfully. The patch
  retries with a full save on older servers that refuse large differences.
- Players see a warning when simultaneous turns end. The server blocks Continue
  from a stale position while allowing the live game to reconnect.

### Removed
- Stand-ins and the lobby's turn limit. The server never plays a human turn
  or fights a player's battles.

### Known limits
- Keep the server and the attacking game running while waiting for a defender.
  A battle in progress has no checkpoint. The relay tests cover the invitation
  and response. A full manual siege still needs testing in HotA.
- Stay connected for battles between players and after simultaneous turns end.

### Server
- See [the merger setup](https://github.com/CantCastThatYet/homm3-play-by-email/blob/v0.1.7/README.md#the-merger) for Windows and Linux configuration.
  Temporary worker credentials apply to a single game and seat. Workers release
  the seat for its owner if combat or a player choice appears.
- `StandIn:*` settings, `PUT /api/relay/games/{id}/turn-limit` and the `LobbyTurnLimit` frame are
  gone. `GET /api/relay` returns only the port. Patches up to 0.1.6 still work with this server.
  Their Turn limit button does nothing.
- The relay acknowledges a world transfer on behalf of an away seat (receipts 0x438 and 0x439 in
  the seat's colour), so the sender no longer waits for the absent player and fails with "Error
  sending data". The transfer stays in the seat's log for the player's return.
- The relay answers "ready for the world" (simultaneous-turn code 0x1003) for an away seat whose
  player ended the turn, so the previous player's HotA sends its world into the seat's log
  instead of waiting. `Merger:Game`, `Merger:Server`, `Merger:Launcher` and
  `Merger:TimeoutSeconds` configure the merger. The server stores its captures through
  `POST .../captures?source=merger`.

## [0.1.6] - 2026-10-27

### Fixed
- A host who leaves mid-turn and continues can end that turn again. Continue left Next Hero,
  Sleep, Move and End Turn disabled; whether it did depended on leftover processor state, which
  in testing was always so for the host and never for a guest.

## [0.1.5] - 2026-10-27

### Changed
- Your seat is saved a second after you stop acting (at most every three seconds) instead of at
  most every ten, so quitting or a crash loses at most the last few seconds.
- Saves go to the server as differences from the previous one. On a 72x72 map a save of about
  2 MB now sends about 150 bytes when nothing changed, 0.5-1.5 KB after a move, a pickup, a
  chest, hiring or a building, and 12-15 KB at a new day. A save takes 20-40 ms in the game.

### Server
- Update the server to take differences. Older servers keep working with this patch: it then
  sends whole saves, as before.

### Known issues
- A host who leaves mid-turn and continues cannot end that turn: HotA's End Turn button stays
  disabled. A guest can. Also in 0.1.4.

## [0.1.4] - 2026-10-26

### Fixed
- Two HotAs of one Windows user signed in as different players: the first one's saves went to the
  second player's seat, and its own seat had nothing to continue from. Each HotA now saves with
  the account it joined the game with.
- Sign out in one HotA no longer breaks a game running in another: it forgets the sign-in on this
  PC and leaves it valid on the server.

### Known issues
- A host who leaves mid-turn and continues cannot end that turn: HotA's End Turn button stays
  disabled. A guest can.

## [0.1.3] - 2026-10-26

### Fixed
- Games on a random map can be continued. Continue looked for the map file, which only the host
  who generated it may have; it now starts on a map that ships with HotA or the game of the same
  size and underground, and then loads the saved game. Not yet possible for Huge, Extra Huge and
  Giant maps without underground, which no shipped map matches.

## [0.1.2] - 2026-10-26

### Fixed
- The day no longer sticks when the host ends the turn and leaves before the last player ends it.
  On Continue the host's start of the day change was discarded as a repeat; the returning game now
  takes messages it never answered only after it has caught up, so its answers are delivered.

### Server
- Needs the 0.1.2 server, which keeps how far each seat's answers were heard. A game saved by an
  older server counts every message as answered.

## [0.1.1] - 2026-10-26

### Added
- Support for HD Mod 5.8 R24, which HD Mod updated itself to. 5.8 R22 still works.

### Changed
- For any other HotA or HD Mod version the installer says to update both through HotA's launcher.
  A fresh install from the official HotA 1.8.1 installer has HD 5.8 R7 and is not supported.

## [0.1.0] - 2026-10-26

### Added
- The first player download: `HeroesPost-Setup` finds HotA, checks its version, installs the patch
  and registers in Add or Remove Programs; it also uninstalls. English or Russian.
- The Heroes Post lobby on HotA's multiplayer screen: accounts, your games, the server's games,
  chat, Create, Join and Continue. The server is chosen in the game.
- Simultaneous-turn games through the server that you can leave and continue at any time. Your
  seat is saved at End Turn, at the start of each day and after you act.
- A server that runs on Linux in Docker, keeps games across restarts, and lets players reconnect
  after a dropped connection without HotA noticing.

### Known issues
- Supports HD Mod 5.8 R22 only. HD Mod updates itself to 5.8 R24 through HotA's launcher; that
  needs 0.1.1 or later.
- Two HotAs on one PC damage each other's drawing when focus switches. The cause is unknown.
- The Linux server has no stand-ins: an away player's seat is not played, and the turn limit is
  not enforced.
