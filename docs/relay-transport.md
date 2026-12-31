# Game relay: our own transport under HotA multiplayer

HotA's TCP/IP multiplayer talks to DirectPlay 4 through two COM objects created with
`CoCreateInstance`: `IDirectPlay4A` (`CLSID_DirectPlay`) and `IDirectPlayLobby3A`
(used only to build the TCP/IP address). The engine's network wrapper (vtable
`00640D14`) maps its methods 1:1 onto those interfaces and handles the 14 documented
DirectPlay system messages.

The adapter replaces both objects with its own implementation
(`native/dplay_relay.cpp`) when the owned game copy contains `HeroesPost.relay.ini`:

```ini
host=127.0.0.1
port=5090
name=red
```

It patches the game executable's `ole32!CoCreateInstance` import; every other class
passes through. Microsoft's `dplayx.dll` is never loaded. All sessions, players,
groups, game messages and chat go to the relay endpoint of `HeroesLobby.Server`
(`Relay:Port`, default 5090, `-1` disables), which holds the authoritative session
state (`src/HeroesLobby.Server/Relay/`). Each client mirrors that state and turns relay
notifications into the DirectPlay system messages the engine expects. The wire format is
documented at the top of `RelayProtocol.cs` and `dplay_relay.cpp`.

The game, HD's simultaneous turns and every game message are unchanged; only the
transport differs. HotA's native TCP/IP join screen lists the relay's sessions.

## Verification, 2026-10-25

- `Native.RelayTest.exe <host> <port>` (built by `native/test.ps1`) drives two
  replacement DirectPlay objects through an independently declared `IDirectPlay4A`
  vtable against a live server: create/enumerate/join, host server player DPID 1,
  system messages with pointers into the caller's buffer, ordered delivery of 200
  messages, a 64 KiB message, chat, groups, player data, buffer-size queries and
  leave notification. 34/34 checks passed.
- Two real isolated HotA clients with the adapter (`artifacts/native/relay-x86`)
  hosted and joined `Judgement Day` through the relay, started with simultaneous turns,
  reached day 1 as Red and Blue, ended both turns and both advanced to day 2 with
  simultaneous turns still active. Relay counters showed 555/93 and 92/548
  messages sent/delivered. No DirectPlay provider was used.
- Existing C# suite: 34/34 passed.

## Away seats and rejoin

Once the host transmits the started world (engine message `0x3E8`), the relay holds
seats: a client that disconnects, closes or destroys its player becomes *away*. The
other clients are not told, so their engines never run HotA's departure, save-and-exit
or AI-conversion paths. The relay logs every game message delivered to each player.

A fresh HotA process takes a held seat back by resuming a capture of that seat:

1. A live client's seat is captured either at its native End Turn (`watch-completion
   <pid> snapshot`) or at an idle adventure-map moment (`capture-current <pid>`). The
   manifest records `relay_consumed`, the number of relay game messages its engine had
   taken.
2. The new process's `HeroesPost.relay.ini` adds `rejoin=<session name>`, `seat=<player
   name>` and `from=<relay_consumed>` (`NativeHost resume` writes `from`). The existing
   resume transaction loads the captured world, both baselines, simultaneous-turn state
   and roster into a single-player scaffold. Its own session setup then reaches the
   relay as `Rejoin` instead of creating a session, and its `CreatePlayer` receives the
   held seat's original player ID.
3. The relay replays the seat's messages from `from` onward. The client withholds them
   from the engine until the resume audit has passed. It then attaches the adventure
   manager's network handler, which native `Start` skipped because the scaffold had no
   transport, and restores the human players' names from the relay. After that it is
   an ordinary participant: it answers the day barrier, receives and merges worlds, and
   broadcasts like the original client.

Until 2026-10-27 the server also used this mechanism for stand-ins: it resumed an away
player's capture in its own HotA copy, which completed the day for the seat. Stand-ins were
removed then. A day now changes only once every player's HotA is in the game; records below
that mention stand-ins predate the removal.

### Verification, 2026-10-25

All runs used two humans on Judgement Day with simultaneous turns, driven by
`.scratch/relay-dev/scenario.sh` and `handover.sh`, and ended turns without moving heroes:

- Blue was captured mid-turn on day 2 and its process killed; Red ended its turn and
  waited at the barrier with no departure dialog. A fresh process resumed Blue's seat
  and ended its turn. Red sent its world, the resumed Blue merged and broadcast, and
  both reached day 3, then day 4.
- Handover: Blue ended day 2 and quit. A stand-in in a third game copy resumed Blue's
  completion capture, and Red ended its turn; both reached day 3. The stand-in was
  captured and closed, and Blue's own copy resumed it. Both ended day 3 and reached
  day 4 with correct player names.
- C# suite 38/38, including relay seat-hold and rejoin tests. Native suite passed;
  `Native.RelayTest.exe` 35/35.

### Deferred messages

While players move simultaneously, HD parks other players' hero-action messages
(`0x41A`, `0x3FD`, `0x422`, ...) in its simultaneous-turn queue instead of applying them.
A seat captured after another player acted that day therefore carries a non-empty queue.
The capture already records those messages. `NativeHost resume` writes them to
`HeroesPost.deferred.bin` and adds `deferred=` to the relay ini. The rejoining client
delivers them first, through the normal receive path, once the resume audit releases game
messages, so HD queues them again itself. They are not counted in `relay_consumed`, which
stays an index into the relay's log for the seat. Without a relay rejoin, a capture with
queued messages is still refused.

### Real play across handovers, 2026-10-25

The development adapter adds `experiment_click_tile_X_Y_Z`. It hovers the tile through
the native mouse-move handler (`0040E2C0`) and then presses it (`0040A530`, map item
`0x25`). One press plots the selected hero's path; a second walks it. Battles used
HotA's auto-combat key. Every run compared both clients' heroes (position, experience,
army), resources and remaining monsters at each new day. Scripts:
`.scratch/relay-dev/leave.sh`, `battle.sh`.

| Run | Map | Who leaves | Result |
|---|---|---|---|
| Moves, resource pickups | Judgement Day | Blue after End Turn on day 2 | Consistent through day 5, including the returned client's moves |
| Host seat | Judgement Day | Red (relay host, ST coordinator) on day 2 | Stand-in completed the day; consistent through day 4 |
| Day 1 | Judgement Day | Blue on day 1; Red on day 1 | Consistent through day 4 |
| Queued messages | Judgement Day | Blue on day 2 after Red had moved (9 queued) | Re-delivered; consistent through day 5 |
| Battles | Too Many Monsters | Blue on day 2; stand-in started late | Consistent through day 4 |

In the battle run Red won a battle on day 1 and lost its hero in another on day 2, while
Blue's seat was away. The stand-in for Blue was started only after Red had already ended
day 2; it replayed the relay's messages and completed the day. Blue then returned and lost
its hero in a battle on the resumed client. Experience, armies, lost heroes, removed
monsters and the AI players' battles agreed on both clients at every new day.

Fixed on the way:

- The relay now keeps the host role with the host's seat and gives it to whoever
  reclaims that seat.
- A resumed client opened with the map view where the single-player scaffold had put it,
  often in unexplored darkness, and its first map click did nothing. It now selects the
  local player's current hero (`00417A80`), which centres the view and rebuilds the path
  map.

Observed, not fixed:

- After each new day, a client shows the other player's heroes with the movement points
  they had at the end of the previous day; their own client shows full movement. Positions
  and everything else agree. This is probably the order of HD's world exchange and new-day
  processing rather than the relay, but it has not been compared against stock DirectPlay,
  which is not available on the test machine.
- A capture costs about 0.35-0.45 s end to end, including starting `NativeHost`, and about
  1.2 MB (110 KB gzipped) on a 36x36 map.

## Playing by hand

The handover no longer needs scripts.

- **Play.** The app's **Play HotA** writes `HeroesPost.relay.ini` with the player's lobby
  token as `ticket=` and opens their HotA copy. Players host and join in HotA's own
  New Game, Multiplayer, TCP/IP screens; the relay lists every session on the server.
  Chat is HotA's own. The relay binds each seat to the account whose ticket created it.
- **Saving.** While HotA runs, the app's seat keeper (`SeatKeeper`) uploads captures to
  `POST /api/relay/games/{id}/captures`: at the start of each day, at most every 20 seconds
  after the player has sent game messages, and at End Turn, through a completion capture
  armed in advance. A capture taken mid-turn no longer disarms the End Turn capture. The
  server keeps the newest captures per seat (`Relay:CaptureDirectory`) and refuses one that
  consumed fewer relay messages than the stored one.
- **Continue.** `POST /api/relay/games/{id}/claim` describes the seat's latest capture. The
  app downloads it, writes `rejoin=`/`seat=` and resumes it, and the seat keeper takes over.
- **Maps.** Captures record the scenario file (`map_file`, from `world+0x1F6D9`), and resume
  starts its scaffold from that map instead of Judgement Day. The scaffold's world is replaced
  by the seat's, and the resume only checks its size and underground
  (`scaffold_geometry_mismatch`). So when the map is not installed, Continue starts the scaffold
  on a map that ships with HotA or the game, of the same size and underground
  (`seat_keeper.cpp`, `Substitutes`). Random maps need this: HotA names them after the players,
  the time and the template (`Nort,SigmaGoidaSkibid 2026.10.26 19;58 {Default}.h3m`), and the file
  exists at most on the host that generated it. No shipped map is Huge, Extra Huge or Giant
  without underground, so such a random game cannot be continued yet. Checked 2026-10-27: Blue
  continued an Air Supremacy game (72, underground) with that map hidden from its copy. It
  resumed on All for One, and both players reached days 2 and 3 with identical worlds.

Relay ini values are written in Latin-1: HotA's session names contain a non-ASCII separator
between the game name and the host's name, and the relay compares raw bytes. Captures and
rejoins also carry the seat's sent-message count (`relay_sent`, `sent=`). The relay logs a
warning when a capture had sent fewer messages than the seat did, because the player's later
actions are then missing from it.

### Verification, 2026-10-25

Two players on Judgement Day, launched with `NativeHost play`. That command runs the same
`RelayPlay` and `SeatKeeper` code as the app's buttons. The game itself was started with
the scripted scenario setup, not by hand in HotA's menus (`.scratch/relay-dev/e2e-run.sh`).
The server had two stand-in copies and a 60-second turn limit.

1. Both seat keepers uploaded a day-1 capture once the map appeared. Each seat was bound to
   its player's account.
2. Blue moved, ended the turn and was killed. Its End Turn capture reached the server first.
   A stand-in resumed it and claimed Blue's seat, and the relay replayed messages 533..556.
   Red moved and ended day 1. On day 2 the stand-in matched Red in heroes, armies,
   resources and monsters; movement points differed as before.
3. Red ended day 2. The stand-in stored its day-2 capture and ended Blue's turn once the
   limit had passed, with its own completion capture stored. On day 3 both clients matched.
4. Blue continued: the claim captured and closed the stand-in, and Blue's HotA resumed the
   capture and rejoined. Blue matched Red. Both moved and ended day 3, and on day 4 they
   matched again.

The C# suite passes, 37 tests. They include the relay's account-bound seats, per-game turn
limits, and a headless app test: Play, the game list and the turn limit, with a fake HotA
launcher. The native suites pass.

Observed, not explained: on Continue the relay warned that the stand-in's capture had sent
174 of the seat's 176 messages. The worlds still matched on days 3 and 4. The two missing
messages may be traffic the stand-in sent after its capture and before it closed. This has
not been checked.

## In-game lobby (game patch)

The adapter can also run as a patch inside the player's own HotA installation, with no
launcher and no desktop app:

- **Loading.** `version.dll` sits in the HotA folder next to
  `HeroesPost.Native.dll`. Windows loads it instead of the system `version.dll`; it forwards
  the 17 real exports and loads the adapter in patch mode. Patch mode still checks the
  supported HotA build, but needs no owned-copy marker, and enables its hooks itself once
  the main menu is up.
- **Relay only for Heroes Post games.** The `CoCreateInstance` redirect is installed at
  start-up but passes every call through to DirectPlay. The lobby switches it on just
  before it drives HotA's own TCP/IP screens. Choosing a connection type by hand switches
  it off again, so normal TCP/IP and the HD+ online lobby are unchanged.
- **Server.** Chosen in the game: with none set, the Heroes Post button opens a server
  window first (Ctrl+V pastes). The lobby and the sign-in window have a Server button to
  change it. It is kept as `server=http://host:port` in `HeroesPost.ini` in the HotA folder.
  Sign-ins are kept per server, so switching back finds the old one.
- **Accounts.** A player is an account on the server: a name and a password that sign in
  from any HotA (see [Accounts](#accounts)). The game folder holds no identity, so players
  can take turns at one HotA folder.
- **The button.** A Heroes Post button sits below Direct Connection in HotA's multiplayer
  screen. Its art is put together at run time from the player's own files: the frame of
  the connection buttons, plain gold from the Cancel button, and the spell scroll
  artifact. No game art is stored in this repository.
- **The window** (`native/lobby_ui.cpp`). It uses HD+'s blue background and gold border,
  its sunken panels, gold bars and 16-pixel icons, and HotA's fonts. It shows:
  - the connection line;
  - **Your games**, the relay seats held by this account: setting up, you are in, away
    with the seat kept, or the server playing your turn;
  - **Games on this server**: name, host and seats, a lock icon for passwords, "playing"
    once started;
  - lobby chat;
  - a hint bar;
  - the buttons **Create**, **Join**, **Continue**, **Sign out** and **Close**.

- **Push, not polling.** The first time the window opens, a worker thread
  (`native/lobby_client.cpp`) opens its own connection to the game relay, separate from
  the one HotA's DirectPlay uses. It finds the port with `GET /api/relay` and sends Hello with
  the lobby token, then `LobbyWatch`. The server (`RelayLobbyFeed`) answers with the
  player's lobby state and the last 30 chat lines. After that it sends a new state only when
  the contents change (any session, seat, start or stored capture; bursts are
  merged over 100 ms), and every new chat line as it is posted. State and chat lines are UTF-8
  JSON inside relay frames; the frame types are listed in `RelayProtocol.cs`. The
  connection stays up after the window closes and redials with back-off (2 to 30 seconds)
  when it drops, so the lobby is current whenever it is opened again. TCP keep-alive probes
  every 30 seconds detect a dead route. The worker posts a mouse move to the game window
  when anything changes while the window is open, and the window repaints only then.
  With an HTTPS server URL, both connections use WinHTTP WebSockets over TLS at
  `/api/relay/socket`. The same relay frames travel over both transports. Redirects and
  plaintext fallback are disabled. An HTTP server URL still selects unencrypted TCP.
- **Create** turns the relay on, then sends HotA's multiplayer dialog the clicks it would
  get from the player: TCP/IP, then Host. HotA's own session-name dialog and scenario setup
  follow. The "Your IP Address" caption is replaced with the server address.
- **Join** turns the relay on with a filter, so session enumeration reports only the
  chosen game. It clicks TCP/IP, waits up to 10 seconds for the session to be listed,
  then clicks its row and Join. Double-clicking a game does the same.
- **Chat**: a `LobbyChat` frame on the same connection; at most 10 lines per 20 seconds per
  connection. The server keeps the newest 200 lines in memory.
- Text conversion: HotA text is in the ANSI code page and is sent as UTF-8. Relay session
  and seat names are raw bytes, which the server keeps as Latin-1 and splits at HotA's
  `0xFA` separator into game and host.
- HotA reports mouse buttons to dialogs as message `0x30A`, with the Windows message
  (`0x201` down, `0x202` up) in the subtype and the position in game coordinates.

### Verification, 2026-10-25

Two patched copies on one machine against a local server, driven with real mouse clicks.
The test moves the cursor over HotA's window and posts the button messages; HD reads the
position from the cursor, which is why posted clicks failed before.

1. Red opened the lobby from the multiplayer screen's new button. It signed in by itself
   as the name typed in HotA. A chat line typed in the lobby reached the server and showed
   in both lobbies.
2. Red pressed **Create**. HotA showed its session-name dialog over the TCP/IP screen.
   After OK, the relay log had `Open create My Game<FA>SigmaGoidaSkibid`, and the server
   listed the game as open with 1 of 8 seats.
3. Blue's lobby listed the game. Blue selected it and pressed **Join**, and landed in
   HotA's scenario setup next to Red (`Open join`, `CreatePlayer BluePlayer`).
4. Red pressed Begin; both accepted HotA's PvP options and reached the adventure map.
   Blue's HotA was then killed. On restart, Blue's lobby showed the game under **Your games**
   as away with the seat kept, and **Turn limit** changed it on the server from 600 to
   1800 seconds.

After the switch from polling to the pushed lobby (same day, same setup): both lobbies
connected over the relay port. A chat line sent from Blue showed in Red's open lobby
within half a second. Red's **Create** made Blue's open lobby list "My Game 1/8" with no
action on Blue's side. Stopping the server showed "Lost the connection... Reconnecting" and
starting it again brought both clients back. **Turn limit** over the new connection is
covered by the server test (`RelayLobbyTests`) but was not pressed in the game.

## Playable from the game alone

The patch now does everything the desktop app did for a relay game, and the server keeps games
through restarts.

### Games survive a server restart

`RelayState` (`src/HeroesLobby.Server/Relay/RelayState.cs`) writes every started game to
`Relay:StateDirectory`, by default a `relay` folder beside the lobby database. Each game is a
folder with `session.json` (the session, its seats and groups, accounts, generations)
and one append-only log per seat. The log holds every frame delivered to the seat, every message
the seat had delivered to others, and the seat's message count. Each record is flushed before the
frame goes on, so a restarted server can replay anything a client may already have received.
Unstarted games are not kept. On start the hub loads the saved games with every seat away and the
host role on the host's seat.

### The game connection survives a dropped connection

When the relay connection drops during a game, the DirectPlay replacement no longer reports a
lost session. It keeps accepting the engine's messages into an outbox (up to 8192 messages or
32 MB) and redials every 1 to 10 seconds. It then sends `Resume`: game, seat, seat generation,
frames received and messages sent. The relay answers with how many of the seat's messages it
has, replays what the client missed, and the client resends the rest. HotA never sees the gap,
so a network blip or a server restart costs nothing. A seat's generation rises whenever a new
process claims it (Continue). An old process that comes back later is refused,
and only then is its session reported lost. A relay that still believes the old connection is
open hands the seat over anyway. TCP keep-alive probes every 15 seconds detect dead routes.

### A resumed seat catches up before it is heard

A process that resumes a capture first works through the relay's replay. On the way it re-executes
part of what the seat already did, so it re-sends messages. Even an End Turn capture taken before a
day changed makes the resumed engine take part in that day change again, and its world transfer is
serialised anew, so it never matches the original byte for byte. It also announces itself: the
current player (`0x3F8`) and simultaneous-turn state (`0x8A2`, `0x8A4`). The other players already
have the real thing, and the announcements set them back. In testing, a live client switched to
"current player is BluePlayer" in sequential play. A resumed host that was replayed another
resumed seat's world transfer failed to load it ("Save file ... was read with errors").

So the relay delivers nothing a claiming process sends until that process reports `CaughtUp`.
The rejoin reply tells the client how many frames the relay will replay. The five-second timer
starts once the restored seat has been given the game's messages and the engine has consumed all
of the replayed frames; with nothing to replay, it starts at that release. When it runs out, the
DirectPlay replacement sends `CaughtUp` from the engine's next poll, without waiting for a message
of its own. If the connection drops, `CaughtUp` is sent again at its place among the resent
messages. Until then the player's map commands are dropped (`hota_adventure::ConfigureCommandGate`);
idle processing, and with it the network poll, goes on. A click in those seconds does nothing,
instead of producing a move or End Turn the relay would discard. If a process never reports, the
relay gives up after three minutes. The other players see exactly what they saw before the player
left. This replaces delivering every re-sent message, which also explains the earlier unexplained
warning about 174 of 176 sent messages.

The first version sent `CaughtUp` only on the seat's next message, at least five seconds after the
last replayed frame was consumed. With nothing to replay, no frame was ever consumed, so the timer
never started. The relay then discarded everything for three minutes, including End Turn, and the
day stuck. Checked 2026-10-26 with two patched HotAs and accounts:

- Blue continued on day 1 with 0 frames to replay and reported catching up 5.0 s after the
  release. The relay discarded only the `0x8A4` announcement. Both ended day 1 and reached day 2.
- Blue left on day 2 and Red ended the day. Blue continued with 4 frames to replay. A real click on
  End Turn 3.2 s into the window did nothing. A click after catching up opened HotA's confirmation,
  and both reached day 3. Both clients' resources and heroes for both players were identical.
- `Native.RelayTest` covers the case without a game: a seat claimed back with nothing to replay
  catches up while only polling; its message from before is not delivered and its next one is.

### Frames the seat never answered wait until it has caught up

Dropping everything a catching-up process sends is right only for the replayed frames the seat had
already answered. A day stuck on 2026-10-26 on the Linux server (no stand-ins): Red (the host and ST
head) ended day 1 and quit. Blue then ended it too. The completion capture is taken inside HD's End
Turn, and a resumed seat answers the day barrier but does not start it. The head starts the day
change when the last player's End Turn (`0x8A2`, `0x1001`) reaches it. On Continue, Red worked
through Blue's 36 frames during the catch-up window. Its start of the day change (`0x8A2/0`, 28 B)
was discarded with the `0x8A4` announcement. Red's game then showed both players done on day 1, and
Blue waited with "Current player is... Red". The earlier host-leaves run passed only because the
stand-in claimed the seat before Blue ended the day.

Now the relay keeps, per seat, how many delivered frames the other players heard the seat answer
(`Heard`): frames posted to a live owner that was not catching up. It is saved with the seat;
records from before it existed count every frame. The CreatePlayer reply for a claimed seat adds
how many of the replayed frames were answered. During catch-up the client gives its engine only
those. The rest, sent while the seat was away or arriving now, waits until `CaughtUp` is sent. The
five-second timer starts once the answered frames are consumed. `CaughtUp` now carries the frame
count where holding began. That tells the relay the client held the rest back, so it counts every
delivered frame as answered. Without the field (patch 0.1.1), it counts none of them.

Checked 2026-10-26 with two R24 HotAs and a local server without stand-ins:

- Red ended day 1 and quit, and Blue ended it. Red continued with 3 frames, all new. The relay
  discarded only `0x8A4`, delivered the day-change start, and both reached day 2. Both ended day 2
  and reached day 3 with identical worlds.
- Both ended day 3 and quit. Red continued alone: it caught up, started the day change and waited.
  Blue continued (1 new frame) and both reached day 4 with identical resources, heroes, armies and
  monsters.
- `Native.RelayTest`: a frame sent while the seat was away is held until the seat has caught up,
  and the answer to it is delivered. Server tests cover the answered count across a restart, and
  `CaughtUp` with and without the field.

### The relay acknowledges worlds sent to away seats

An engine that transmits a world (`0x3E8`..`0x3EB`) waits for two receipts from every
recipient, `0x438` and `0x439`, and after a minute or so asks "Error sending data. Keep
trying??". When the recipient seat is away, the relay now answers both in its place, with the
seat's colour and id in the header (the colour is taken from the seat's own messages and, after
a restart, from the frames in the other seats' logs). The transfer itself stays in the away
seat's log for its player's return; the receipts count as the relay's, not as messages the
seat's next process has to account for.

Checked 2026-10-27 on a copy of the test game's server state (`.scratch/daychange`): a HotA
resumed from Blue's day-1 End Turn capture, with nobody else online, received Red's stored
End Turn difference from the replay, merged, ran the AI turns (the same hero moves as the
real game, one random object-visit outcome apart) and sent the new day; without the receipts
it sat at "Sending Data 67%" until the error dialog, with them it went on to day 2 with the
map ready. For the replay to reach the engine as new, the seat's `Heard` had to equal the
capture's `relay_consumed`; the catch-up otherwise discards the resumed game's answers.

The last human in the chain cannot be given that day change as a replay, checked 2026-10-28 in
four runs: fed the merger's AI actions and world as the relay would replay them, its engine
ignores them and stays on day 1 without the AI's current-player announcement, and with it HD
releases its hold and the engine computes the AI turns itself and sends its own new day. The
engine has no "who computes the AI" flag: each client runs the turn loop only to the next human,
hands the world over and waits, re-enacting AI messages, until a world arrives; the last human
has no next human, so its loop runs on through the AI and the new day. A merger that changed the
day for an absent last player must therefore leave a capture of that seat at the new day, which
the player resumes from. Showing that player the AI turns would take a patch that puts the client
into the same handoff wait instead of releasing the loop.

### The merger

The 2026-10-28 Windows runs covered two players in both orders. The local 2026-12-31
runs also covered three humans on Free for All. Blue and Tan both closed HotA after End
Turn. Red finished last. Two prestarted workers took about 13 seconds each to forward
Blue's world and save Tan's next day. Red saved a 77,377-byte difference. Both players
continued successfully, and all three advanced into week three. A Linux container
running Wine and Xvfb also loaded a snapshot from just after all three End Turns,
with everybody offline. Blue passed its world on, Tan ran the AI and Red opened day two.
Only Tan needed a fresh save in that test. Timings depend on the map and host.

`MergerService` keeps a bounded pool of HotA processes at the main menu with
`HEROESPOST_MERGE=standby`. A worker signals readiness in its private profile. The
server writes a temporary sign-in and atomically hands over an assignment for one
game and seat. The process exits after that assignment. The sign-in exists only in
memory on the server and is revoked on exit, timeout or cancellation. Relay players
see the person as away while a worker is connected.

What HD needs, found on the way:

- A player who is done sends its world to the next in the chain only after that one answers
  "ready" (0x8A2 code 0x1002 answered by 0x1003). The relay answers for an away seat whose
  latest capture is an End Turn for the current day (`RelayHub.ForAwaySeat`), so the world lands in the seat's log.
- The first participant, on taking a new day, sends 0x8A2/0xd, a 243-byte 0x8A2/0x1006 roster
  that differs every day, 0x3F8 and 0x8A2/0xd. Until a later client receives these, its engine
  stays with the first player as current player and HD's day counter at the old day: a capture
  then is inconsistent (`resume_st_date_or_hero_count_mismatch` on resume), and the client is not
  on its turn. So an away first player gets a merger run too, which takes the day, announces it
  and quits without capturing.
- A seat is captured from the merger only when it is the chain's last (no successor) and changed
  the day, and only once the first player's announcement has set its day; the merger waits up to
  eight minutes for it. Every other seat keeps its End Turn capture: on Continue the relay replays
  the frames the merger took as heard, the engine re-enacts the AI turns and takes the new day,
  and its own answers are discarded.
- If the first player ends last, the capture may already contain every Done flag.
  The save precedes the native call that starts the handoff. On a restart the
  engine can announce a new date with yesterday's End Turn button still disabled.
  For that case the server includes the final recorded Done in the answered
  replay. It can rewind through presence messages, but never through another
  world, a move or a battle. The relay discards the duplicate handoff.
- The saved End Turn table identifies the last colour by its missing successor. Both
  intermediate and last participants have role 1. An intermediate seat can clear its
  done flag immediately after it forwards a world.

On startup and whenever a game or capture changes, the scheduler checks for absent
players with a completed turn on the latest saved day. It ignores mid-turn saves.
The first colour acts on a later colour's Done or the new day's world. Later colours
act on a predecessor's complete transfer (`LoadEnd`). A five-second rescan covers missed
events. Failed jobs that still have work back off for 2, 4, 8 and up to 60 minutes.
Each active game has room for the first and last engines simultaneously. One
extra engine per configured slot may wait on a human defender. The server
restores the replay position at least
as far as the latest saved capture's consumed frame count. If both world receipts
from a later player reached disk before the session metadata, the server also
treats that transfer as answered. A single receipt or mismatched senders are
insufficient. A subsequent battle or new day remains pending.

### Waiting for a player

A direct battle request (0x3ED) stays in the defender's message log. The relay
records the requesting seat and replay position. Only the defender's own client
can answer with the matching message to that seat. An invitation that arrives
during a worker claim stays out of that worker's inbox. The server releases it
and prevents reassignment. The lobby keeps the seat away and shows a required
action of `Battle` or `Decision`. The player returns with **Continue**.

While an opponent waits for the defender, that worker's timeout is suspended.
An invitation survives a relay restart. The live battle and the attacker's
in-memory state still require the running game processes. Keep the server up
through the fight. Native sequential play and PvP still require live players.

If the worker's own seat enters battle or encounters an unrecognized dialog,
it exits and the server requests the owner. The player resumes from their
last save and replays the pending transfer. No mid-battle snapshot is made.
The worker only acknowledges a recognized informational dialog with a single
OK button. Quick Combat must be off on Windows. Wine disables it at startup.

### Seat saving in the patch

`native/seat_keeper.cpp` does what the app's `SeatKeeper` did, inside the game:

- it arms the End Turn capture;
- it captures the turn in progress once each new day, and a second after the player stops
  acting, at most every three seconds. A capture takes 20-40 ms inside HotA on a 72x72 map
  (`captureStatus` polled every 20 ms, 2026-10-27);
- it zips the capture folder itself (stored entries) and uploads it to
  `POST /api/relay/games/{id}/captures` with the token its game was opened with. The server files a
  capture under its sender's seat, and the sign-in file belongs to the Windows user: when a second
  HotA signed in as another player, the first one's captures went to that player's seat, and its
  own seat had none to continue from (2026-10-27);
- after the first upload it sends each capture as a difference from the last one the server
  stored (`native/capture_delta.cpp`, `POST .../captures/delta`): copies of the old zip and the
  new bytes, with both zips' SHA-256. The server rebuilds the capture, checks it and stores it as
  usual. It answers 412 when its latest capture is another one, and the patch then sends the whole
  capture. It also falls back to a full capture on a 413 from an older server. A 404
  disables differences for that process. Both upload routes now use the capture size
  limit, including differences larger than the 16 KiB JSON request limit.
- it deletes the process's older capture folders.

Differences, checked 2026-10-27 on Air Supremacy (72x72) with two R24 HotAs and a local server:
captures of 1.94 MB went as 148-163 bytes when nothing had changed and 1,326-1,472 bytes after a
hero's move. Red, killed after a move, continued from a capture the server had rebuilt from
differences, with the hero where it had walked.

A capture of a 72x72 map is about 2.5 MB uncompressed.

### Continue

**Continue** requires a started game, an away seat and a saved position. The game ID
and seat ID distinguish identically named games and identically named players. A seat
in a day change shows as changing day until the worker disconnects.

1. A worker thread calls `POST /api/relay/games/{id}/resume`. The server builds the resume image from the latest capture (`NativeResumeImage`, now shared
   with `NativeHost resume`) and returns one package (`ResumePackage.cs`): the image, the queued
   messages, the replay start, the sent count, the map and the seat id.
2. The patch checks that the map is installed. It writes `HeroesPost.<pid>.resume.bin`,
   `HeroesPost.<pid>.deferred.bin` and `HeroesPost.<pid>.continue.ini`, tagged with its own process
   id, and restarts HotA with the same command line and `HEROESPOST_CONTINUE=<pid>`, so only that
   HotA reads them. `version.dll` in the new process waits for the old one to exit before the game
   starts.
3. The new process renames the ini so a failure cannot loop, waits for the main menu, and then:
   - turns the relay on with `only=`, `rejoin=`, `seat=` and `seatid=`;
   - runs the same adapter commands `NativeHost resume` uses;
   - starts the one-player scaffold under the seat's own name, because HD remembers the
     scaffold's player name as its multiplayer name;
   - accepts the scaffold map's own dialogs (intro, day events), whose world is about to be
     replaced;
   - waits until the resumed world is verified.

Rejoin now also names the seat by id, because two players may share a name. A failure shows a
message box and is written to `HeroesPost.keeper.log`.

### Who is in the game

The lobby state now lists every seat of the player's games with its state: Online or Away (since
when).

- **Lobby.** The row for each game shows how many players are in; hovering it lists them.
- **Notices.** During a game the patch keeps the lobby connection up. It writes notices to the
  adventure screen's chat area: a player left (seat kept), came back, or is played by the server;
  the connection to the server was lost or restored; the turn was saved on the server; welcome
  back after Continue.
- **F7** opens a players window. It shows each seat's name and color, whether they are in the
  game or away and for how long, and whether their turn is ended (from HD's simultaneous-turn
  rows).

### Accounts

A player is an account: a name and a password. Any HotA signs in to it, so the same player
continues their games from another computer, and players taking turns at one HotA folder stay
apart.

- **Server** (`Accounts.cs`). `POST /api/account` registers a name and password and returns a
  token; `POST /api/account/sign-in` returns a new token for the account; `POST
  /api/account/sign-out` ends the calling token only; `GET /api/account` says whose a token is.
  Every sign-in has its own token, and only token hashes are stored (table `tokens`).
  Passwords are PBKDF2 hashes, as game passwords are. Names are 3 to 20 Latin letters, digits,
  spaces, dots, dashes or underscores, unique regardless of case, so HotA in any code page can
  show them. Registering and signing in are limited to 20 tries a minute per address.
- **Players from before accounts** (made by `POST /api/players`) keep their id and their games:
  registering while signed in with their token turns that player into the account. The
  database upgrade (`user_version` 2) moves version 1's one token per player into `tokens`.
- **Where the sign-in is kept.** Not in the HotA folder: in the Windows user's
  `%LOCALAPPDATA%\HeroesPost\accounts.ini`, one line per server with its token and the
  account name, which stays after signing out to be offered next time. `HEROES_POST_PROFILE`
  names another directory for it, as it does for the desktop app. A `token=` left in
  `HeroesPost.ini` by an older patch moves there on start.
- **In the game.** Opening Heroes Post without a sign-in for the server shows a sign-in window:
  account name, password, **Sign in**, **Register** and **Cancel**. The password is typed into
  an engine edit that never draws itself; a canvas over it shows one star per character. A
  player from before accounts sees the same window, worded to register and keep their games.
  If the server stops accepting the sign-in (signed out elsewhere, a new database), the lobby
  closes and the window opens. **Sign out** in the lobby forgets the sign-in on this PC and
  returns to the window. It no longer ends it on the server: another HotA of the same Windows
  user may be playing with it.
- **The lobby's windows and the screen.** HotA keeps no copy of the main menu's art under its
  dialogs (the window manager's backup screen is null), and the lobby is larger than the
  multiplayer dialog under it, so its edges used to stay on the menu after it closed. The patch
  saves the screen before its windows open and puts it back after each closes.
- **In-game names.** When the lobby starts a game it writes the account's name into HotA's
  player name field, so every player appears in the game under their account name. HotA's own
  multiplayer name is kept per folder, so on its own it cannot tell players apart.

Two HotAs running at once on one PC break each other's drawing when their windows swap focus:
the main menu under a dialog loses its buttons and text, or a dialog's area stays blank, and it
stays broken when the window gets focus back. Without the patch, from two folders, both on HotA's
multiplayer screen and then six focus swaps straight away: the first-started HotA was damaged in
9 of 9 runs, in full-screen and in windowed mode alike. One HotA swapping with Notepad at the same
timing was intact in 3 of 3; swaps started after a pause sometimes leave both intact. The cause
is not known. Ruled out: shared DLL sections, files written on focus changes, the named event
`Heroes III` (WinMain's single-instance check; nothing else uses it) and the named section every
HotA opens (Explorer opens it too). It matters for testing two players on one PC, not for players
on their own computers: test on two machines or a virtual machine.

Checked 2026-10-26, two HotAs with their own `HEROES_POST_PROFILE`, first from one folder and
then from two:
a typed password showed as stars; registering, a wrong password and a taken name behaved as
above; a player from before accounts kept their id; Red hosted and Blue joined as
"redplayer" and "bluekeeper"; Blue left and pressed Continue while Red played on, and its
tagged files were used and then deleted; Sign out made the old token invalid and the window
offered "redplayer" again.

### Simultaneous turns are on

Seats can only be saved during simultaneous turns, so a game hosted with the lobby's **Create** starts
with them on. HD loads the PvP options that the host's Begin shows (and then sends to every player)
from its saved `HD+.Settings`. Entry 13 is the tick, written to `hd+0x21000a`. Entry 12 is the end
date as a day number, which HD converts to the dialog's "month week day" digits at `hd+0x21000e`.
The patch hooks that loader (`hd+0x184550`). When the lobby's Create started the setup, the patch
then ticks the option and sets the end date to 9 4 7 (day 252), the latest the dialog takes.

The host still sees the dialog and could untick it; the patch then warns in the game as before. HD
saves the accepted options as usual, so the host's copy remembers them for its next game, as if
they had been ticked by hand. Games set up through HotA's own TCP/IP buttons are not touched.

Checked 2026-10-26: the host's saved options were "off, 1 1 6". The dialog opened ticked with
947, both clients held day 252 and simultaneous turns, each patch uploaded its day-1 capture, and
both players ended day 1 and reached day 2.

### Leaving

Closing HotA, killing it, or choosing **Main Menu** in System Options all leave the seat away.
Main Menu sends `DestroyPlayer` and `Close`, which the relay turns into an away seat. No departure
message reaches the other players, and their game goes on.

### Verification, 2026-10-26

Two patched copies of HotA on one machine against a local server, no desktop app, on the
72x72 map Air Supremacy:

1. Red (host) created the game from the lobby. Blue joined. Red ticked Simultaneous turns in HD's
   PvP options and both reached the map. Each patch uploaded a day-1 capture by itself (no app),
   and an End Turn capture when the day ended.
2. **Server restart with both players in the game** (earlier run): both clients redialled within
   six seconds and resumed their seats. The relay had nothing to replay or resend. HotA showed
   nothing, and the day then advanced normally.
3. **Host leaves at the start of day 2**, before any day-2 capture: HotA killed while the turn
   message was still open. Red started HotA again and pressed **Continue**. HotA restarted into the
   seat, resumed from the day-1 End Turn capture, worked through the day change again, and
   reported catching up. The relay held back 8 of its messages. Both ended day 2 and reached day 3.
   Both clients' resources for both players were identical.
4. **Blue leaves at the start of day 3** and continues the same way. Both reached day 4, identical.
5. **Both leave at the start of day 4, then the server restarts with nobody connected.** The game
   was restored from disk. Both pressed Continue at the same moment. Red got the notice "BluePlayer
   is back in the game". Both reached day 5, identical.
6. **Main Menu** in System Options during a game: the relay held the seat and Red's game went on.
7. **F7** opened the players window with both players, their colors, "you" / "in the game", and
   their turn state. Notices ("Welcome back...", "... is back in the game", "Lost the
   connection...") showed in the adventure screen's chat area.
8. Server tests: 44 pass. They include a restart with live clients resuming, a half-open
   connection taken over, an old process refused by generation, rejoin by seat id, and a resumed
   seat that is not heard until it catches up. `Native.RelayTest.exe` passes, including a dropped
   connection with messages sent both ways while it was down. The native unit suites pass.

Broken on the way and fixed: the relay delivered a resumed seat's re-sent day change twice, which
broke the host on its next Continue; the scaffold renamed the player in HD's settings; two players
with the same name could not rejoin; and the server lost track of stored captures across a
restart.

### A continued turn's buttons

Patches 0.1.0 to 0.1.5 could leave Next Hero, Sleep, Move and End Turn disabled after Continue.
On 2026-10-27 the host continued mid-turn always had them disabled, and the guest never did. The
resume refreshes the adventure screen with HD's post-reload routine `011753D0` (`resume_session.cpp`).
That routine takes a flag in ECX: nonzero enables the four buttons, zero disables them. HD's own
callers set it explicitly (`xor ecx, ecx` after End Turn, `mov ecx, 1` for an unfinished turn;
found by scanning R24's calls to it). The patch called it with no argument, so whatever ECX held
decided. A Frida watchpoint on End Turn's flags caught the disabling write inside that call. The
patch now passes 1 for a turn in progress and 0 for a finished one; HotA enables the buttons
itself when the next day starts.

Checked 2026-10-27 with two R24 HotAs and a local server: Red (host) continued mid-turn on day 1
and on day 2, ended the turn both times, and both players reached days 2 and 3. Red also continued
from its day-1 End Turn capture after Blue had ended the day, worked through the day change, and
had its buttons back on day 2.

### Limits

- When simultaneous turns end, for example after day 252 or on human contact,
  HotA must stay connected. After 15 seconds in sequential play, an updated client
  warns the player and reports the seat as live only. The server preserves this flag
  across restarts and refuses a stale save. A network reconnect with the original
  running process still works. Use HotA's multiplayer saves for sequential play.
- The first capture of a process, and any the server cannot take as a difference, is uploaded
  whole and uncompressed (2 to 2.5 MB on a 72x72 map).
- A player who quits mid-turn still loses what they did since the last capture (at most about
  four seconds). The relay now delivers those actions only once, but the resumed world lacks them.
- Four or more humans, direct PvP, elimination during a day change and returning
  to a map with a non-ASCII file name still need coverage.
- The host can archive a game after everyone has left. Optional inactivity archiving
  moves files to `.archive`. Operators still manage disk space and permanent deletion.
- A sign-in token is stored in plain text in the Windows user's `accounts.ini` and, during a
  Continue, in the tagged continue file.
- Account password changes and single-use recovery codes are available through
  [the PowerShell helper](../native/HeroesPost-Account.ps1). Desktop guest identities
  still have no recovery code.
- HD's start-up update check once replaced `HD_HOTA.dll` in a test copy. The launcher now sets
  `<Update.CheckAtStart> = 0` in owned copies.
