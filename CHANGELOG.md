# What changed

Both players always need the same version.

## 0.2.1 (26 December 2026)

Most of these fixes were played in test games, with both copies on one PC. The Armory fix and the last text changes were only checked with the mod's offline tests. Two people have not played this version yet.

**Games that closed**

- Fixed: the host's game could close when both players hired the same person, or when the host dismissed, sold or moved somebody the friend had just sent out
- Fixed: the host's game could close when the host answered "stop the current research?" just after the friend had changed the research
- Fixed: the friend's game could close if the Armory was open while the host sold or lost a dropship

**Battles**

- Fixed: a save the host made while the friend's soldier was moving was lost without a word. In Iron Man, "Save and quit" then left the battle unsaved. The game now says why it cannot save yet
- Fixed: a soldier who walked out of the zone while the host was asked whether to leave was left behind. The mission now goes on
- Fixed: an order given after End turn is no longer cut off by the end of the turn
- If the friend cannot load a battle, or quits to the main menu, the host is told, commands all soldiers, and End turn does not wait. Their Reload map button brings them back in
- The friend sees the mission's goals change, and the notices the host sees, such as a soldier panicking or bleeding

**World map**

- While you have a yes/no question open, the friend's orders are answered with "busy". They can give them again a moment later
- The friend can no longer launch a dropship while you change its crew or equipment
- If the connection drops while the friend downloads the map, their old map stays paused until they are back
- Items moved in a soldier's pack show up in the right place at once, and the list of past fights stays up to date
- Fixed: a short hitch on both PCs about every 11 seconds while the clock runs

**Panel and texts**

- Messages no longer cover each other, and the F6 window fits on a 1280x720 screen
- The mouse wheel over the F6 window no longer changes the floor in a battle, and Enter on a message no longer opens the chat
- Several texts said something that was not true, for example that your clock is paused in a battle

## 0.2.0 (25 December 2026)

Checked with the mod's own offline tests only. Nobody has played this version yet.

- The friend watches the host's air battles as a radar picture
- Fixed: the world map got slower during a long session
- Fixed: joining by PC name instead of by address could fail
- Fixed: End turn, so that neither player's click undoes the other's
- Fixed: a soldier sent to a dark corner walks as far as it can see, instead of refusing
- Fixed: a friend waiting for the host's mission could open their own campaign and lose what they played
- The friend is told when aliens reach a base, and has time to read how the campaign ended
- The host is told that leaving a battle for the main menu stops hosting
- Safer against broken or hostile messages from the network

## 0.1.1 (25 December 2026)

- New name: the mod is now called **Xenonauts 2 Co-op**. Nothing else changed.

## 0.1.0 (25 December 2026)

The first public version.

- One campaign for two: the same world map, money and research, live on both screens
- A new campaign starts with two bases, one for each of you
- The friend can choose research, order workshop projects, build, hire, rename soldiers and direct aircraft on the game's own screens
- Shared ground battles: each of you commands your own soldiers, and the other player's soldiers carry a tag
- Chat and pings, on the world map and in battles
- If the friend's connection drops, their game gets back in by itself
- With F6 the host chooses what the friend may do
