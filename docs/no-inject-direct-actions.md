# Injection-free direct actions

Most of Infinite Tool works by injecting `mombasa.dll` and calling the game's own functions.
Some operations don't need that: the engine exposes **request flags** that it polls every frame,
so writing them from outside the process triggers the same behaviour with no injection and no
game-code execution. That makes those operations usable on builds the injected feature set can't
target (e.g. the current retail campaign).

Direct actions are data-driven in [`Data/DirectActions.json`](../src/InfiniteTool/Data/DirectActions.json),
keyed by game version, so new builds are added by editing JSON — no code changes.

```
version -> action id -> [ { Offset, Op, Value, Size } ]
  Offset : module-relative address (image base added at runtime)
  Op     : "or" | "and" | "set"
  Value  : operand
  Size   : bytes (1/2/4/8)
```

At runtime `DirectActionRunner` finds the campaign/legacy `HaloInfinite` process (by image path,
never an Easy Anti-Cheat process), reads its file version, opens it with a direct-memory
`PinvokeRemoteProcess` (no bridge), and applies the writes.

## `revert`

Mirrors the engine's `game_revert()`, which is simply:

```c
void game_revert(void) {
    helper();              // sets the request flag if a revert is allowed
    revert_type_flag |= 0x0C;
}
void helper(void) {
    if (revert_allowed())  // read-only check
        revert_request_flag |= 0x20;
}
```

So a revert is two OR-writes: `0x20` into the request flag and `0x0C` into the type flag. The game
consumes both (clears them) and reloads the last checkpoint.

### Flag offsets by build

| Build | request flag (`\| 0x20`) | type flag (`\| 0x0C`) | notes |
|---|---|---|---|
| `6.10021.16272.0` (speedrun) | `0x3E79960` | `0x3E79AC8` | `game_revert` `0x2684E78`, helper `0x2684E04` |
| `6.10026.18197.0` (retail)   | `0x3B43DD8` | `0x3B43F40` | helper `0x110D8EC`; `game_revert` wrapper not needed |

Image base is ASLR'd per launch; offsets are stable, so they're always applied as base-relative.

### Finding the offsets on a new build

The flags are what the per-frame checkpoint checker reads. On the retail build the `game_revert`
script wrapper never executes (no console) so its page stays encrypted, but the shared helper it
calls *does* run on death — so after dying once, locate the helper's
`or byte [rip+..], 0x20` / `mov [rip+..], al` pair; those two RIP targets are the request and type
flags. Confirm by writing them during gameplay and watching for the checkpoint reload.
