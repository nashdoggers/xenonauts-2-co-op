# Strategy mirror (based on chuanman2707's mod)

**Original mod by [chuanman2707](https://github.com/chuanman2707): [Xenonauts-2-Multiplayer](https://github.com/chuanman2707/Xenonauts-2-Multiplayer)**, imported from commit `16b69f17d6e3ee5a253ca7fecd15d940693db616`. Integration: Nash Doggers.

chuanman2707 gave permission for this use, on condition that he is credited in the description with a link to his repository. Keep that credit in the pack manifest and in anything built from this folder. The upstream repository has no licence file, so this permission does not automatically extend to other projects.

The host streams its campaign to one guest, who sees the geoscape live. The host's game decides everything: whatever the guest does is a request that the host checks and carries out.

- Always on: text chat (Enter, T in a battle), pings on the map and in a battle (hold G and click), renaming soldiers.
- Allowed from the start, and the host can switch each off in F6: the guest runs the clock, chooses research, orders workshop projects, builds and hires, launches and directs aircraft, in F6 or with the game's own buttons (each click becomes an order: `ProjectClicks.cs`, `BuildClicks.cs`, `AircraftButtons.cs`, `RenameLink.cs` in `src/Orders`). `-x2coop.allowAll=0` starts with these off (the guest may then only pause and slow the clock).
- Ground battles, the same: the guest watches the battle on the game's own screen and commands some of the soldiers by clicking (half, or a number the host chooses in F6 or with `-x2coop.battleGuestSoldiers=3`). The start options `-x2coop.battleWatch=0` and `-x2coop.battleOrders=0` set what the two boxes begin as. Left off, the guest waits on the map.
- On until the host unticks it in F6 under Aircraft: the guest watches the host's air combat as a radar picture (`-x2coop.airWatch=0` makes the box begin unticked).
- Tested in hidden runs with both copies on one PC, and played between two PCs over Radmin on 25 December 2026 (one ground mission and the world map around it).

## Changes from upstream

- `src/Session`: bounded join watchdog, so a stalled guest cannot hold the host's clock forever. The deadline is armed before any other work in `QueueOnAccept`.
- `src/Net/PeerFilter.cs`: the host refuses peers outside loopback, private and link-local IPv4 and Radmin's 26.x range. Traffic is unencrypted and the connect key is public: use a password-protected Radmin network and never forward the port.
- Version `0.2.0`, so it will not pair with an upstream build. The manifest targets game 7.29.0.
- Upstream's journal, plans and deploy scripts are not copied: see the original repository.

## Build

`tools/build-mirror-pack.ps1 -GameDir <Xenonauts 2 folder> -OutputRoot <new folder>`

Host zip: `tools/build-playtest-kit.ps1 -PackDir <built x2coop folder> -OutputRoot <folder>`. Friend zip: `tools/build-friend-zip.ps1 -PackDir <the same x2coop folder> -OutputRoot <new folder>`. Build both from the same pack, or the two games refuse each other. The host zip includes `Check-Connection.cmd`, a read-only check of each PC and of the link between them (source `tools/mirror-kit/check.ps1`, offline test `tools/Test-ConnectionCheck.ps1`).

In the game, F6 opens the panel. It uses UDP port 27960. Logs are in `Logs/x2coop-<pid>.log` inside the active profile. The guest's own warnings, errors and state lines arrive on the host as `x2coop-friend-<pid>.log` beside it, without names and addresses (`src/Reports/`).
