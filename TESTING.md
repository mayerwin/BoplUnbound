# Testing

## Automatically

The bench in the BoplFix repository (`tests/bench`) runs several copies of the game against each other on one PC, without
Steam, and compares what they simulate. Its README explains how to set it up. For example:

```
py -3 run_bench.py rules ... --mods BoplFix.dll,BoplUnbound.dll --rounds 8 --latency 40 --jitter 25
    --cfg com.boplunbound.cfg:Rules:SizePercent=200@0 --cfg com.boplunbound.cfg:Rules:RechargePercent=300@0

py -3 run_bench.py clicks ... --mods BoplUnbound.dll
    --env "BENCH_CLICKS@0=lobby:more_speed*2;results:less_gravity" --env "BENCH_CLICKS@1=results:more_recharge"

py -3 run_bench.py eight ... --mods BoplUnbound.dll --peers 8
    --cfg com.boplunbound.cfg:Multiplayer:ExperimentalNetworked8=true
```

Each PC writes `Round rules: ...` to its log at the start of a round; they must be the same everywhere. Run it again after
every update of the game.

## By hand

1. **Local:** Play, look at the panel top right, set size x2, start a round: big slimes. After the round, reset: normal again.
2. **Online, 2 PCs:** the guest changes a rule in the lobby; the host sees it. Play a round, change another rule on the
   winner screen, play on.
3. **One player without the mod:** the panel names them and says that normal rules apply.
4. **More than 4 players:** `ExperimentalNetworked8 = true` on every PC, 5 or more accounts. The lobby row grows with the 5th
   player; every slime spawns, moves, and has its own colour; play several rounds. The log says `started an N-player game`.
