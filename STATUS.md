# Status

Version 0.3.1, for Bopl Battle 2.5.1.

## What changed in 0.3.1

- With 5 or more players, a round broke off as soon as one of the players 5 to 8 used the **Beam**: the game has its
  charging sound for 4 players only. They now use the sounds of players 1 to 4, and are heard walking and jumping too.
- The installer knows mods that are switched off (BoplFix 1.3.0 has a screen for that).

## What changed in 0.3.0

0.2.0 was a full copy of an early BoplFix with the player-count work on top. That copy had gone stale (BoplFix had
moved on, and both patched the same places when installed together), so it is gone: BoplUnbound now holds only what is
its own, and works with or without BoplFix. New: the rules (size, speed, gravity, recharge) and their panel.

## Rules: done

Tested with the bench of the BoplFix repository (several copies of the game playing each other): 2 and 3 players, up to
8 rounds, with and without network delay, with BoplFix and with another weapons mod, changes made by the host and by a
guest in the lobby and between rounds, a player without the mod. Always in sync.

Measured in the running game: slime radius 0.76 -> 1.52 at x2 and 0.304 at x0.4; usual running speed 19 -> 38 at x2 and
9.5 at x0.5; pull while falling half at x0.5; recharge timers three times as fast at x3.

## More than 4 players online: experimental, off by default

The game is built for 4: its start message, its table of button presses per tick, its spawn points and its team colours.
This mode, installed only when `ExperimentalNetworked8` is on:

- sends the full list of players in a message of its own (`RosterEx`, 120 bytes), which replaces the game's start message
  when there are more than 4;
- keeps the button presses of players 5 to 8 in a second queue, in step with the game's, and applies them right before
  each tick;
- adds spawn points next to the map's own (at the distance the game uses for team-mates), team colours, and lobby boxes;
- raises the Steam lobby's limit.

If one part can't be installed, none is. A game with 4 players or fewer runs the game's own code.

**Fixed in 0.3.0:** the round never began with 5 or more players. The game uses the first byte of its "received" messages
both for the player's number and to mark lobby pings (5) and their answers (6), so those of players 5 and 6 were lost.
Also: abilities changed between rounds by players 5 to 8 now count, their delay is taken into account, and later rounds
no longer start twice.

Tested on one PC: 5 players for 3 rounds, 8 players for 2 rounds with changed rules. In sync, no errors.

**Still to be seen in a real game over Steam:** joining and leaving while the lobby has more than 4 players, a player
dropping out in the middle of a match, a slow connection among 8.

**Known limits:** players 5 to 8 have no jump and landing sounds; replays only hold the first 4 players; some
achievements only look at players 1 to 4.
