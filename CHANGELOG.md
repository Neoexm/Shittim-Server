# Changelog

## v2026.12.17 - 2026-12-16

Replaces the v2026.12.16 release.

- Fixed the mitmproxy installer failing on `/VERYSILENT`. The bundled setup now uses mitmproxy's InstallBuilder unattended options.
- `Install missing` skips prerequisites that are already ready and stops after a failed install.
- Fixed CA trust setup when the certificate path contains spaces.
- Error details in the Control Center are displayed as text in the overview, page loader and page error views.
- The Control Center release workflow now runs its tests before publishing.

## v2026.12.16 - 2026-12-16

Changes since v2026.8.18.

### Added

- Cafe layouts can be saved, renamed, deleted, loaded and copied from a visitable cafe. Built-in furniture templates use the same placement path, which updates furniture inventory and comfort together.
- Field Survey season attendance and Work Support streak attendance now have saved progress, reward claims, makeup or restore actions, and mail delivery for eligible rewards left unclaimed when a campaign ends.
- Student frames can be listed, acquired and attached through the client protocol. The selected frame is included with account attachment data.
- Arena battles record damage reports for recent matches, and the client can request that history.
- The Scenario Collection protocol has a response for clients that request it during navigation.
- An optional client ExcelDB patch corrects mismatched shop titles only when the expected row and goods match.
- Tests cover attendance rollover, seasonal and streak rewards, Cafe layouts, equipment responses, max commands, student frames, arena opponents, shop stock, mail history, dungeon rewards and client patch behavior.

### Changed

- Regenerated the FlatData models from the current recovered client schema. Updated the table loader and mappings for added, removed and shifted fields, including attendance, character, shop, event and tactical relay data.
- Shittim Control Center now uses a grouped navigation rail, clearer page headings, lighter content panels, revised forms and tables, and a quieter status area. The item grant picker shows item names without raw asset paths; the configuration status updates while the server state changes.
- Local game resource editing is now opt-in through `AutoPatchClientResourceFiles`. grap64 management is off by default. The IAS patch handles the current login and Stamp endpoints, while patch state checks the installed DLL before restoring it.
- Event scheduling keeps events with ordinary story, shop and mission content available while closing their World Raid portions. The client ExcelDB and table catalog checksums are kept in step when event rows are written.
- The `max` character command also fills weapons, equipment and unique gear. Existing pieces are updated instead of creating duplicates, and requested star grades are retained.
- Battle Pass responses now use the product group for the active season, and login includes the matching purchase information.
- Grand Assault, Joint Firing Drill, Final Restriction and Permanent Raid remain available. Raid season controls and documentation now reflect the supported modes.

### Fixed

- A completed basic attendance book rolls over to day one at the daily reset, including accounts with older or duplicate history rows. Repeated claims do not grant another reward; completed event books expire instead of reopening.
- Cafe visitor state, first-entry acknowledgement, preset loading and furniture placement now use persisted account data. Copying a guest layout respects the owner's copy setting and available furniture.
- Equipment equip responses identify the removed piece so the client can update its inventory after equipping.
- Echelon preset groups and slots are created or repaired when missing, and saved loadouts retain their intended slots and extension type.
- Account login repairs dangling character references in teams and the representative slot when the character table is complete, preventing those references from blocking the client.
- Mail receipt history uses the receipt date for paging, keeps claimed mail out of the inbox and prevents a second claim.
- Gem shop stock uses the current daily or weekly group, enforces purchase limits and rejects products outside the current stock.
- School Dungeon first-clear and three-star rewards pay once, while sweeps pay regular drops. Item Retrieval and Time Attack battle results, rewards and progress are carried across requests.
- Campaign and dungeon sweeps now include item and equipment changes and mission progress in their combined response. Action Point spending, hard-stage clears, shop purchases and school-dungeon clears advance the corresponding missions.
- Daily mission claims check the current reset window, and daily milestone progress updates when eligible missions are claimed.
- Arena rejects the player's own account as an opponent, updates arena mission progress and keeps recent battle reports.
- Client patching discards stale restore state after a game update and avoids adopting changes it did not write. The Control Center updater handles install paths containing brackets or non-ASCII characters.
- IRC responds to `PING` with the matching `PONG` token. Friend ID cards use the character's client ID.

### Removed

- Total Assault and World Raid entry points, protocol handlers, services, scheduling, coordinator and raid console. Their event and lobby buttons are hidden; the supported raid and challenge modes above are unchanged.
- The obsolete inface config patch and its Control Center setting.

### Verification

- All 391 server tests and 74 Control Center tests passed locally. The hosted release build passed 295 server tests; 96 tests require a local client Excel dump and are excluded on the clean hosted runner.
