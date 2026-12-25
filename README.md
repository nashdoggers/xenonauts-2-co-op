# Xenonauts 2 Co-op

![Xenonauts 2 Co-op: play one campaign with a friend](pictures/cover.jpg)

Play one Xenonauts 2 campaign with a friend. One of you hosts, the other joins and sees the same world map live. You run the campaign together and fight ground battles side by side, each with your own soldiers.

**By Nash Doggers. Based on [Xenonauts-2-Multiplayer](https://github.com/chuanman2707/Xenonauts-2-Multiplayer) by [chuanman2707](https://github.com/chuanman2707), used with permission.** Unofficial: not made or supported by Goldhawk Interactive.

> **This is an early test version.** Expect bugs. It runs beside your own campaigns and does not touch them, but save your co-op campaign often.

## Pictures

Each of you commands your own soldiers. The other player's soldiers carry a tag.

| One fight, two squads | Pings show both of you the target |
| --- | --- |
| ![An alien drone explodes between both squads](pictures/battle.jpg) | ![Both squads around an alien drone, with a ping on it](pictures/aliens.jpg) |
| **One world map, live for both** | **The friend's own base** |
| ![World map with two bases, a UFO, chat and pings](pictures/world-map.jpg) | ![The friend's base with its own soldiers, scientists and engineers](pictures/friend-base.jpg) |
| **A place for the friend's base** | **The friend orders workshop projects too** |
| ![Choosing a place for the friend's base on the world map](pictures/second-base.jpg) | ![The workshop on the friend's screen](pictures/friend-workshop.jpg) |

Real pictures from the game, taken with the mod's test build: two copies on one PC, both played by a script that keeps the soldiers and aliens in action.

## What you need

- Two Windows PCs, each with **Xenonauts 2 7.29.0** from Steam, set to the same language
- **The same version of this mod** on both, and no other mods. Any difference and the game refuses to connect
- [Radmin VPN](https://www.radmin-vpn.com/) (free) with both of you in the same password-protected network, or the same home network. The text file in your zip says how

## Install

Each of you downloads **one** zip from [Releases](../../releases). Decide first who hosts: the campaign is saved on the host's PC. Do not take "Source code", that is for developers. What changed in each version is in the [change list](CHANGELOG.md).

| | Zip | What to do |
| --- | --- | --- |
| **Host** | `Xenonauts-2-Co-op-HOST-...zip` | Extract it, read `READ-ME-FIRST.txt`, start the game with `Start-Coop-Test.cmd`. It uses its own save folder. |
| **Friend** | `Xenonauts-2-Co-op-FRIEND-...zip` | Nothing to run: copy the `Mods` folder into the game's save folder and switch the mod on under MODS. See `HOW-TO-INSTALL.txt`. |

The host starts or loads a campaign, presses **F6** on the world map and clicks **Host a game**. The friend presses **F6** at the main menu, types the host's Radmin address and clicks **Join**.

**Windows may warn you.** The mod is new and not signed, so your browser or Windows may say the file is not commonly downloaded, or "Windows protected your PC". Choose Keep, or More info and then Run anyway, only if you downloaded it from this page. If Windows asks whether the game may use the network, click Allow.

## What you can do together

| | Host | Friend |
| --- | --- | --- |
| World map, time, money, bases | yes | sees it live, can pause and change speed |
| Research, workshop projects, building, hiring | yes | yes, on the game's own screens |
| Launching and directing aircraft | yes | yes, on the game's own map and windows |
| Renaming soldiers | yes | yes |
| Ground battles | commands their soldiers | commands their soldiers, by clicking as in a normal battle |
| Chat (Enter, or T in a battle) and pings (hold G and click) | yes | yes |
| Starting missions, equipping soldiers, selling, transfers, popup decisions, cancelling workshop projects, demolishing, dismissing people, placing new bases, buying aircraft | yes | no, the host does it |
| Air combat | flies it | watches it as a radar picture |

The friend may do everything marked "yes" from the start. With F6 the host can switch off research, workshop projects, building and hiring, aircraft, the clock, ground battles and the picture of air combat. Chat, pings and renaming soldiers are always on. If the friend's connection drops, their game gets back in by itself, also in the middle of a battle.

## Good to know

- Exactly two players. A third cannot join.
- Both of you play the same organisation with shared money and research.
- **A new co-op campaign starts with two bases.** The host places the first one as usual and closes the windows that open, such as the one of the first mission (it stays on the map), then the game asks for a place for the friend's. It is free, has the same buildings, people and aircraft, and that starting set costs nothing a month. The friend's screens open there; nothing stops either of you from working in the other's base. Right click skips it, and F6 offers it again while there is only one base, also in an older campaign, but not in a tutorial campaign.
- **Your co-op campaign is saved on the host's PC, inside the extracted folder** (`Profile\Saves`). Do not delete that folder. The host always starts with `Start-Coop-Test.cmd`: started from Steam, the co-op campaign is not in the list.
- **Before you stop**, the host saves on the world map. In Iron Man, leave with the game's own *Save and Quit*. Closing the window loses everything since the last automatic save.
- The connection is not encrypted. Use a password-protected Radmin network and never forward the port (UDP 27960) on your router.
- There is no password in the game itself: anyone in the same Radmin or home network can join while you host, so share that network only with your friend.
- While connected, the friend's mod sends its own error and status lines to the host's PC. After a crash it also sends the end of its last log and the crash lines of the game's log. Windows name, PC name, e-mail and network addresses are taken out first, and it goes to nobody else. The friend can switch it off in F6.

## Found a bug?

Open an [issue](../../issues) and say what you both saw and when. The host's log is `Profile\Logs\x2coop-<number>.log` in the extracted folder. Read it before you post it.

## For developers

The mod is in [mirror/](mirror/README.md), with how it works, how to build it and what was changed from upstream. The three research files in `src/Chungus.Coop.Game.StrategyCommands/GuestResearch` belong to it too. The repository holds no game files, player builds or saves.

[Goldhawk's X2 modding documentation](https://github.com/GoldhawkInteractive/X2-Modding/wiki) is the loader reference. Xenonauts 2 is by Goldhawk Interactive.
